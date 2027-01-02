using System.Text.Json;
using Core.EventLog;

namespace Game.LogServer;

// Generated plans already reserve an isolated RunState folder. No new config or
// database grants are required. Direct/legacy collectors without a plan remain unchanged.
internal sealed class CollectorHealth
{
    private readonly object gate=new();
    private readonly string path;
    private readonly FileStream ownership;
    private readonly CancellationTokenSource stop=new();
    private readonly Task loop;
    private readonly Action<string> report;
    private CollectorHealthSnapshot state;
    private bool warned;

    private CollectorHealth(string path,FileStream ownership,CollectorOptions options,Action<string> report)
    {
        this.path=path;this.ownership=ownership;this.report=report;
        var now=DateTimeOffset.UtcNow;
        state=new(CollectorHealthContract.Version,options.GroupId,options.ExpectedDatabase!,Guid.NewGuid(),Environment.ProcessId,
            now,now,CollectorHealthPhase.Starting,0,0,0,null,null,0);
        Publish();
        loop=RunAsync();
    }
    internal static CollectorHealth? TryCreate(CollectorOptions options,Action<string> report)
    {
        if(options.StopFile is null||string.IsNullOrWhiteSpace(options.ExpectedDatabase)||
            Path.GetFileName(options.StopFile)!=$"LogServer.{options.ScopeFolder}.stop")return null;
        FileStream? owner=null;
        try
        {
            string path=Path.ChangeExtension(options.StopFile,"health.json");
            string dir=Path.GetDirectoryName(path)!;
            VerifyDirectory(dir);
            VerifyFile(path);VerifyFile(path+".lock");
            owner=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            return new CollectorHealth(path,owner,options,report);
        }
        catch(Exception ex){owner?.Dispose();try{report($"Collector health unavailable: {ex.GetType().Name}");}catch{}return null;}
    }
    private static void VerifyDirectory(string dir)
    {
        for(DirectoryInfo? d=new(dir);d!=null;d=d.Parent)
            if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Unsafe health directory.");
    }
    private static void VerifyFile(string path)
    {
        // Reject links, including dangling links, and directories.
        var info=new FileInfo(path);
        if(info.LinkTarget!=null||Directory.Exists(path)||(info.Exists&&(info.Attributes&FileAttributes.ReparsePoint)!=0))
            throw new IOException("Unsafe health file.");
    }
    internal void BeginScan(){lock(gate)state=state with {Phase=CollectorHealthPhase.Scanning};}
    internal void CompleteScan(int failures)
    {
        lock(gate)state=state with { Phase=failures==0?CollectorHealthPhase.Waiting:CollectorHealthPhase.ScanErrors,
            LastScanUtc=DateTimeOffset.UtcNow,LastScanFailures=failures };
    }
    internal void RecordCommit(int lines,long bytes)
    {
        lock(gate)state=state with {CommittedLines=checked(state.CommittedLines+lines),CommittedBytes=checked(state.CommittedBytes+bytes),
            CommittedBatches=checked(state.CommittedBatches+1),LastCommitUtc=DateTimeOffset.UtcNow};
    }
    private void Publish()
    {
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try
        {
            CollectorHealthSnapshot snapshot;
            lock(gate){state=state with {HeartbeatUtc=DateTimeOffset.UtcNow};snapshot=state;}
            VerifyDirectory(Path.GetDirectoryName(path)!);VerifyFile(path);
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;JsonSerializer.Serialize(stream,snapshot);stream.Flush();}
            File.Move(temp,path,true);created=false;
            warned=false;
        }
        catch(Exception ex)
        {
            if(!warned){warned=true;try{report($"Collector health write unavailable: {ex.GetType().Name}");}catch{}}
        }
        finally{if(created)try{File.Delete(temp);}catch{}}
    }
    private async Task RunAsync()
    {
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
            while(await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))Publish();
        }
        catch(OperationCanceledException)when(stop.IsCancellationRequested){}
    }
    internal async Task FinishAsync(bool failed)
    {
        try
        {
            stop.Cancel();await loop.ConfigureAwait(false);
            lock(gate)state=state with {Phase=failed?CollectorHealthPhase.Faulted:CollectorHealthPhase.Stopped};
            Publish();
        }
        finally{ownership.Dispose();stop.Dispose();}
    }
}
