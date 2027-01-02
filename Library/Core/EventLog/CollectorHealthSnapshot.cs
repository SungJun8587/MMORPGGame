namespace Core.EventLog;

// Advisory process telemetry, not an authorization or durable delivery receipt.
public enum CollectorHealthPhase { Starting=1, Scanning=2, Waiting=3, ScanErrors=4, Stopped=5, Faulted=6 }

public sealed record CollectorHealthSnapshot(
    int Version, int GroupId, string Database, Guid RunId, int ProcessId,
    DateTimeOffset StartedUtc, DateTimeOffset HeartbeatUtc, CollectorHealthPhase Phase,
    long CommittedLines, long CommittedBytes, long CommittedBatches,
    DateTimeOffset? LastCommitUtc, DateTimeOffset? LastScanUtc, int LastScanFailures);

public static class CollectorHealthContract
{
    public const int Version=1;
    public const int MaxSnapshotBytes=16*1024;
    public static readonly TimeSpan Freshness=TimeSpan.FromSeconds(15);
    public static bool Valid(CollectorHealthSnapshot? s,int group,string database,DateTimeOffset now)=>
        s is not null&&s.Version==Version&&s.GroupId==group&&group>=0&&s.Database==database&&
        s.RunId!=Guid.Empty&&s.ProcessId>0&&Enum.IsDefined(s.Phase)&&
        s.StartedUtc.Offset==TimeSpan.Zero&&s.HeartbeatUtc.Offset==TimeSpan.Zero&&
        s.StartedUtc<=s.HeartbeatUtc&&s.HeartbeatUtc<=now.AddSeconds(5)&&
        s.CommittedLines>=0&&s.CommittedBytes>=0&&s.CommittedBatches>=0&&s.LastScanFailures>=0&&
        ValidTime(s.LastCommitUtc,s)&&ValidTime(s.LastScanUtc,s);
    private static bool ValidTime(DateTimeOffset? t,CollectorHealthSnapshot s)=>
        t is null||(t.Value.Offset==TimeSpan.Zero&&t.Value>=s.StartedUtc&&t.Value<=s.HeartbeatUtc);
    public static bool Fresh(CollectorHealthSnapshot s,DateTimeOffset now)=>
        now-s.HeartbeatUtc<=Freshness&&s.HeartbeatUtc<=now.AddSeconds(5);
    public static double? LinesPerSecond(CollectorHealthSnapshot? previous,CollectorHealthSnapshot current,DateTimeOffset now)
    {
        if(previous is null||previous.GroupId!=current.GroupId||previous.Database!=current.Database||
            previous.RunId!=current.RunId||!Fresh(current,now)||current.Phase is CollectorHealthPhase.Stopped or CollectorHealthPhase.Faulted||
            current.CommittedLines<previous.CommittedLines)return null;
        double seconds=(current.HeartbeatUtc-previous.HeartbeatUtc).TotalSeconds;
        if(seconds<=0||seconds>60)return null;
        return (current.CommittedLines-previous.CommittedLines)/seconds;
    }
}
