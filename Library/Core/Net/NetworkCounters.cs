namespace Core.Net;

/// <summary>Lifetime service counters. Fields are sampled independently, not a transactional snapshot.
/// TLS byte counts are plaintext; TCP counts socket payload. Pending is logical queued/in-flight bytes.</summary>
public readonly record struct NetworkCounters(long Connected, long Disconnected, long Rejected,
    long ReceivedBytes, long SentBytes, long PendingSendBytes, long SendBudgetRejections)
{
    public long ActiveSessions => System.Math.Max(0, Connected - Disconnected);
}
