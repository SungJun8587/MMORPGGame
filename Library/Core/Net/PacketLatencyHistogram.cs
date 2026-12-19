using System;
using System.Diagnostics;
using System.Threading;
namespace Core.Net;

public readonly record struct PacketLatencySnapshot(long Count, long P50Us, long P95Us, long P99Us);

/// <summary>Cumulative approximate handler duration; fixed memory, independent atomic bucket reads.</summary>
public sealed class PacketLatencyHistogram
{
    private static readonly long[] Bounds = { 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 25000, 50000, 100000, 250000, 500000, 1000000, long.MaxValue };
    private readonly long[] _counts = new long[Bounds.Length];
    public void RecordElapsed(long start) => RecordMicroseconds((long)(Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000));
    public void RecordMicroseconds(long us)
    {
        if (us < 0) return;
        int i = Array.BinarySearch(Bounds, us);
        Interlocked.Increment(ref _counts[i < 0 ? ~i : i]);
    }
    public PacketLatencySnapshot Snapshot()
    {
        Span<long> counts = stackalloc long[Bounds.Length];
        long total = 0;
        for (int i = 0; i < counts.Length; i++) { counts[i] = Interlocked.Read(ref _counts[i]); total += counts[i]; }
        return new(total, Percentile(counts, total, .50), Percentile(counts, total, .95), Percentile(counts, total, .99));
    }
    private static long Percentile(ReadOnlySpan<long> counts, long total, double fraction)
    {
        if (total == 0) return 0;
        long rank = (long)Math.Ceiling(total * fraction), sum = 0;
        for (int i = 0; i < counts.Length; i++) { sum += counts[i]; if (sum >= rank) return Bounds[i]; }
        return long.MaxValue;
    }
}
