using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Core.EventLog;
using MySqlConnector;

namespace Game.LogServer;

internal static class AuditFileArchive
{
    private static readonly Regex Location=new(@"^Channel([0-9]{2,10})-Zone([0-9]{2,10})-Instance([0-9]{2,10})\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    internal sealed record SavedCheckpoint(long Bytes,long Rows,byte[] Hash,DateTime UpdatedUtc);
    internal static string ValidateRelative(CollectorOptions opt,string relative)
    {
        string full=ArchiveSafety.SafeJoin(opt.Root,relative);
        var parts=relative.Split('/');
        if(parts.Length!=5||parts[0]!=opt.ScopeFolder||relative.Length>512||
            !(opt.GroupId==0?parts[1]=="AccountServer":parts[1] is "GatewayServer" or "ZoneServer")||
            !parts[3].StartsWith("Run-",StringComparison.Ordinal)||!Guid.TryParseExact(parts[3][4..],"N",out Guid run)||run==Guid.Empty||
            parts[3]!=$"Run-{run:N}"||!EventLogFormat.TryGetPrefix(parts[4],out _))
            throw new InvalidDataException("Unexpected sealed audit file identity.");
        var m=Location.Match(parts[2]);
        if(!m.Success)throw new InvalidDataException("Invalid location.");
        int channel=int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture),zone=int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture),instance=int.Parse(m.Groups[3].Value,CultureInfo.InvariantCulture);
        if(parts[2]!=FormattableString.Invariant($"Channel{channel:D2}-Zone{zone:D2}-Instance{instance:D2}")||
            (opt.GroupId==0&&(channel!=0||zone!=0))||(opt.GroupId>0&&channel<=0)||
            (parts[1]=="GatewayServer"&&zone!=0)||(parts[1]=="ZoneServer"&&zone<=0))
            throw new InvalidDataException("Noncanonical audit location.");
        return full;
    }
    private static byte[] FileId(string relative)=>SHA256.HashData(Encoding.UTF8.GetBytes(relative));
    private static async Task<SavedCheckpoint> ReadCheckpointAsync(MySqlConnection db,string relative,CancellationToken ct)
    {
        using var cmd=new MySqlCommand("SELECT relative_path,content_hash,total_bytes,byte_offset,event_count,completed,updated_utc FROM log_file_checkpoints WHERE file_id=@id",db);
        cmd.Parameters.AddWithValue("@id",FileId(relative));
        using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)||r.GetString(0)!=relative||r.GetInt64(2)<=0||r.GetInt64(2)!=r.GetInt64(3)||r.GetInt64(4)<=0||!r.GetBoolean(5))
            throw new InvalidDataException("Complete matching checkpoint required.");
        return new(r.GetInt64(2),r.GetInt64(4),(byte[])r.GetValue(1),DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc));
    }
    private static void RequireAge(string source,SavedCheckpoint cp,LogRetentionRule rule)
    {
        DateOnly cutoff=rule.FileCutoff(DateOnly.FromDateTime(DateTime.UtcNow));
        string name=Path.GetFileName(source);int dash=name.LastIndexOf('-');
        DateOnly date=DateOnly.ParseExact(name.Substring(dash+1,8),"yyyyMMdd",CultureInfo.InvariantCulture);
        if(date>=cutoff||DateOnly.FromDateTime(File.GetLastWriteTimeUtc(source))>=cutoff||DateOnly.FromDateTime(cp.UpdatedUtc)>=cutoff)
            throw new InvalidDataException("Audit file age or checkpoint age insufficient.");
    }
    private static async Task RequireSourceAsync(FileStream stream,SavedCheckpoint cp,CancellationToken ct)
    {
        if(stream.Length!=cp.Bytes||!(await SHA256.HashDataAsync(stream,ct)).SequenceEqual(cp.Hash))
            throw new InvalidDataException("Source differs from committed checkpoint.");
        stream.Position=0;
    }
    private static void MatchManifest(CollectorOptions opt,ArchiveSafety.Manifest m,SavedCheckpoint cp)
    {
        if(m.Kind!="AuditFile"||m.GroupId!=opt.GroupId||m.Database!=opt.ExpectedDatabase||
            m.Files[0].PlainBytes!=cp.Bytes||m.Files[0].Rows!=cp.Rows||m.Files[0].PlainHash!=ArchiveSafety.Hex(cp.Hash))
            throw new InvalidDataException("Archive does not match scope/checkpoint.");
    }
    internal static async Task ArchiveAsync(CollectorOptions opt,LogRetentionPolicy policy,string relative,string output,CancellationToken ct)
    {
        if(!policy.Enabled)throw new InvalidDataException("Archive policy disabled.");
        string source=ValidateRelative(opt,relative);ArchiveSafety.RequirePlainFile(source);
        await using var db=await LogDbReadAccess.Open(opt,ct,true);
        var cp=await ReadCheckpointAsync(db,relative,ct);
        RequireAge(source,cp,policy.ForGroup(opt.GroupId));
        await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        await RequireSourceAsync(input,cp,ct);
        string dir=ArchiveSafety.NewDirectory(opt.Root,output);
        const string name="audit.jsonl.gz";
        await using(var file=new FileStream(ArchiveSafety.SafeJoin(dir,name),FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            await using(var gzip=new GZipStream(file,CompressionLevel.Optimal,true))await input.CopyToAsync(gzip,ct);
            file.Flush(true);
        }
        var data=await ArchiveSafety.DescribeAsync(dir,name,cp.Rows,cp.Bytes,ArchiveSafety.Hex(cp.Hash),[],ct);
        await ArchiveSafety.WriteManifestAsync(dir,new(ArchiveSafety.Version,"AuditFile",opt.GroupId,opt.ExpectedDatabase!,DateTimeOffset.UtcNow,
            null,null,null,null,relative,ArchiveSafety.Hex(FileId(relative)),[data]),ct);
        Console.WriteLine($"Audit archive verified: {cp.Rows} committed lines. Source retained.");
    }
    internal static async Task QuarantineAsync(CollectorOptions opt,LogRetentionPolicy policy,string archive,string quarantine,CancellationToken ct)
    {
        if(!policy.Enabled||!policy.AllowFileQuarantine)throw new InvalidDataException("Quarantine disabled.");
        archive=ArchiveSafety.Outside(opt.Root,archive);
        quarantine=ArchiveSafety.Outside(opt.Root,quarantine);
        if(ArchiveSafety.Inside(archive,quarantine)||ArchiveSafety.Inside(quarantine,archive))throw new InvalidDataException("Archive and quarantine must be disjoint.");
        var m=await ArchiveSafety.ReadVerifiedAsync(archive,ct);
        if(m.Kind!="AuditFile"||m.RelativePath is null)throw new InvalidDataException("Audit archive required.");
        string source=ValidateRelative(opt,m.RelativePath);ArchiveSafety.RequirePlainFile(source);
        await using var db=await LogDbReadAccess.Open(opt,ct,true);
        var cp=await ReadCheckpointAsync(db,m.RelativePath,ct);
        MatchManifest(opt,m,cp);RequireAge(source,cp,policy.ForGroup(opt.GroupId));
        string destination=ArchiveSafety.CreateParents(quarantine,m.RelativePath);ArchiveSafety.RequireAbsent(destination);
        if(!string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(destination),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new IOException("Quarantine must use same drive/root.");
        // The original remains held read-only (delete sharing allows a rename on Windows).
        // Offline operation is mandatory; no overwrite and no automatic permanent delete.
        await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
        {
            await RequireSourceAsync(input,cp,ct);
            ct.ThrowIfCancellationRequested();
            File.Move(source,destination,false);
        }
        if(await ArchiveSafety.HashFileAsync(destination,ct)!=m.Files[0].PlainHash)
            throw new InvalidDataException("Quarantine verification failed; retained archive is available.");
        Console.WriteLine("Verified source moved to quarantine. No permanent deletion; checkpoint retained.");
    }
    internal static async Task RestoreAsync(CollectorOptions opt,string archive,CancellationToken ct)
    {
        archive=ArchiveSafety.Outside(opt.Root,archive);
        var m=await ArchiveSafety.ReadVerifiedAsync(archive,ct);
        if(m.Kind!="AuditFile"||m.RelativePath is null)throw new InvalidDataException("Audit archive required.");
        _=ValidateRelative(opt,m.RelativePath);
        await using var db=await LogDbReadAccess.Open(opt,ct,true);
        var cp=await ReadCheckpointAsync(db,m.RelativePath,ct);MatchManifest(opt,m,cp);
        string dest=ArchiveSafety.CreateParents(opt.Root,m.RelativePath);ArchiveSafety.RequireAbsent(dest);
        string temporary=dest+"."+Guid.NewGuid().ToString("N")+".restore.tmp";bool created=false;
        try
        {
            await using(var input=new FileStream(ArchiveSafety.SafeJoin(archive,m.Files[0].Name),FileMode.Open,FileAccess.Read,FileShare.Read))
            await using(var gzip=new GZipStream(input,CompressionMode.Decompress))
            await using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;byte[] buffer=new byte[65536];long bytes=0;int n;
                while((n=await gzip.ReadAsync(buffer,ct))>0){bytes=checked(bytes+n);if(bytes>cp.Bytes)throw new InvalidDataException("Restore exceeds expected length.");await file.WriteAsync(buffer.AsMemory(0,n),ct);}
                if(bytes!=cp.Bytes)throw new InvalidDataException("Restore length mismatch.");
                file.Flush(true);
            }
            if(await ArchiveSafety.HashFileAsync(temporary,ct)!=m.Files[0].PlainHash)throw new InvalidDataException("Restore hash mismatch.");
            ct.ThrowIfCancellationRequested();File.Move(temporary,dest,false);created=false;
            Console.WriteLine("Verified audit file restored to original relative path; existing checkpoint retained.");
        }
        finally{if(created)try{File.Delete(temporary);}catch{}}
    }
}
