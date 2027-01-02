using Game.Tool;
using static Game.Tool.EventLogCollectionDiagnostics;
using System.Security.Cryptography;
using System.Text;

internal static class CollectionDiagnosticsTests
{
    internal static async Task Run()
    {
        static void Check(bool ok,string name){if(!ok)throw new InvalidOperationException(name);Console.WriteLine("PASS: "+name);}
        var now=new DateTime(2027,1,2,0,0,0,DateTimeKind.Utc);
        var relative="Group01/ZoneServer/Channel01-Zone01-Instance01/Run-"+Guid.NewGuid().ToString("N")+"/GOLD-20270101_0001.jsonl";
        Check(Canonical(1,relative),"canonical sealed filename");
        Check(!Canonical(2,relative)&&!Canonical(1,relative.Replace("Channel01","Channel00")),"group and channel scope");
        var root=Path.Combine(Path.GetTempPath(),"event-diagnosis-"+Guid.NewGuid().ToString("N"));
        var path=Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] bytes=Encoding.UTF8.GetBytes("sample\n");await File.WriteAllBytesAsync(path,bytes);
            File.SetLastWriteTimeUtc(path,now.AddMinutes(-10));
            var f=new LogServerMonitorService.FileCandidate(relative,bytes.Length,SHA256.HashData(Encoding.UTF8.GetBytes(relative)),File.GetLastWriteTimeUtc(path));
            var cp=new Checkpoint(relative,bytes.Length,bytes.Length,1,true,now.AddMinutes(-9),SHA256.HashData(bytes));
            Check(ClassifyFile(f,null,now,true)==State.MissingCandidate,"old no checkpoint");
            Check(ClassifyFile(f with {ModifiedUtc=now},null,now,true)==State.Pending,"new no checkpoint");
            Check(ClassifyFile(f,null,now,false)==State.Unknown,"clock mismatch");
            Check(ClassifyFile(f,cp with {Offset=1,Complete=false},now,true)==State.Stalled,"old partial");
            Check(ClassifyFile(f,cp with {Bytes=99},now,true)==State.Conflict,"checkpoint size mismatch");
            Check(ClassifyFile(f,cp,now,true)==State.MetadataComplete,"metadata only");
            Check(await VerifyHashAsync(root,f,cp,CancellationToken.None)==State.Verified,"actual SHA256");
            Check(await VerifyHashAsync(root,f,cp with {Hash=new byte[32]},CancellationToken.None)==State.Conflict,"same-size hash mismatch");
            Check(DelayStatus(now.AddMinutes(-5),now)=="등록 지연"&&DelayStatus(now.AddMinutes(2),now)=="시계 불일치 후보","lag boundary and clock skew");
        }
        finally{Directory.Delete(root,true);}
    }
}
