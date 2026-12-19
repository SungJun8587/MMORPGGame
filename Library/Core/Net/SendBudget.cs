using System;
using System.Threading;
namespace Core.Net;

// Logical outstanding payload bytes, not physical heap size.
internal sealed class SendBudget
{
    private readonly long _limit;
    private long _pending, _rejected;
    public SendBudget(long limit) => _limit = limit >= 0 ? limit : throw new ArgumentOutOfRangeException(nameof(limit));
    public long Pending => Interlocked.Read(ref _pending);
    public long Rejected => Interlocked.Read(ref _rejected);
    public bool TryReserve(int bytes)
    {
        while (true)
        {
            long current = Pending;
            if (current > long.MaxValue - bytes || (_limit > 0 && current > _limit - bytes))
            {
                Interlocked.Increment(ref _rejected);
                return false;
            }
            if (Interlocked.CompareExchange(ref _pending, current + bytes, current) == current) return true;
        }
    }
    public void Release(long bytes) => Interlocked.Add(ref _pending, -bytes);
}
