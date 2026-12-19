using System.Diagnostics;
using Core.Net;
using Core.Util;
using Game.ZoneCore;
using static Game.Server.Stress.Program;

namespace Game.Server.Stress;

// Reuse these objects across all rounds, so high-water retained references remain measurable.
internal sealed class TimerWorkload : IDisposable
{
    private long _clock;
    private readonly TimerWheel _wheel = new(0);
    private sealed record HeapJob(int Index);
    private readonly TimerHeap<HeapJob> _heap = new();
    private readonly PendingRequests<int> _pending;

    public TimerWorkload() => _pending = new PendingRequests<int>(maxPerOwner: 1024, clock: () => _clock);

    public WorkResult Run(int count, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        int responses = 0, cancelled = 0, expired = 0, fired = 0, heapFired = 0;
        var ids = new long[count];
        var handles = new TimerHandle[count];
        var heapIds = new ulong[count];
        var ownerCounts = new Dictionary<long, int>();
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            // Spread across owners so the per-owner limit is never exceeded.
            long owner = 1 + i / 128;
            ids[i] = _pending.Register(owner, 20, _ => responses++, reason =>
            {
                if (reason == PendingFailure.Timeout) expired++;
                if (reason == PendingFailure.Cancelled) cancelled++;
            });
            Check(ids[i] != 0, "Request unexpectedly rejected.");
            ownerCounts[owner] = ownerCounts.GetValueOrDefault(owner) + 1;
            handles[i] = _wheel.Schedule(20, () => fired++);
            heapIds[i] = _heap.Schedule((ulong)_clock + 20, new HeapJob(i));
        }
        Check(_pending.Count == count && _wheel.Count == count && _heap.Count == count, "Registration count mismatch.");
        int expectedResponses = 0, expectedCancelled = 0, expectedTimeout = 0, expectedTimers = 0, expectedHeap = 0;
        for (int i = 0; i < count; ++i)
        {
            long owner = 1 + i / 128;
            if (i % 3 == 0)
            {
                Check(!_pending.TryComplete(ids[i], -owner, 0), "Wrong owner completed a request.");
                Check(_pending.TryComplete(ids[i], owner, 1), "Response was not accepted.");
                expectedResponses++;
            }
            else if (i % 3 == 1)
            {
                Check(_pending.Cancel(ids[i]), "Request cancellation failed.");
                expectedCancelled++;
            }
            else expectedTimeout++;

            if ((i & 1) == 0)
            {
                Check(_wheel.Cancel(handles[i]), "Timer cancel failed.");
            }
            else expectedTimers++;
            // Force lazy tombstone compaction with far more cancellations than live jobs.
            if (i % 8 != 7) Check(_heap.Cancel(heapIds[i]), "Heap cancel failed.");
            else expectedHeap++;
        }
        _clock += 10;
        Check(_pending.Advance() == 0 && _wheel.Advance(_clock) == 0, "Timer fired early.");
        _heap.RunDue((ulong)_clock, _ => heapFired++);
        Check(heapFired == 0, "Heap fired early.");
        _clock += 10;
        Check(_pending.Advance() == expectedTimeout, "Request timeout count mismatch.");
        Check(_wheel.Advance(_clock) == expectedTimers, "Timer wheel callback count mismatch.");
        _heap.RunDue((ulong)_clock, job =>
        {
            Check(job.Index == 7 + 8 * heapFired, "Heap equal-due FIFO order changed.");
            heapFired++;
        });
        Check(responses == expectedResponses && cancelled == expectedCancelled && expired == expectedTimeout,
            "A request did not receive exactly one terminal callback.");
        Check(fired == expectedTimers && heapFired == expectedHeap, "Timer callback count mismatch.");
        Check(_pending.Count == 0 && _wheel.Count == 0 && _heap.Count == 0, "Pending objects retained.");
        foreach (long owner in ownerCounts.Keys) Check(_pending.CountOf(owner) == 0, "Owner index retained.");
        _wheel.Clear();
        foreach (var handle in handles) Check(!_wheel.Cancel(handle), "Stale timer handle still valid.");
        _heap.Clear();
        return new("timer+pending", 3L * count, watch.Elapsed.TotalMilliseconds, new()
        { ["responses"] = responses, ["cancelled"] = cancelled, ["timeouts"] = expired,
          ["wheelFired"] = fired, ["heapFired"] = heapFired, ["pending"] = _pending.Count });
    }

    public void Dispose() => _pending.Dispose();
}
