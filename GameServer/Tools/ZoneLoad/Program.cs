using System.Diagnostics;
using Game.ZoneCore;

if (args.Length > 4 || !Read(0, 10, 1, 120, out int seconds) ||
    !Read(1, 4, 1, 32, out int producers) ||
    !Read(2, 1000, 1, 100000, out int rate) ||
    !Read(3, 0, 0, 50000, out int budget))
{
    Console.Error.WriteLine("Usage: ZoneLoad [seconds 1..120] [producers 1..32] [ratePerProducer 1..100000] [inboxBudgetUs 0..50000]");
    return 2;
}
using var zone = new Zone(new ZoneConfig { ZoneId = 1, TickIntervalMs = 50,
    MaxInboxSize = 4096, MaxInboxWorkUs = (uint)budget, TimerResolutionMs = 0 });
long accepted = 0, rejected = 0, completed = 0;
Action<Zone> work = _ => Interlocked.Increment(ref completed);
if (!zone.Start()) return 3;
var clock = Stopwatch.StartNew();
Task[] tasks = Enumerable.Range(0, producers).Select(_ => Task.Factory.StartNew(() =>
{
    long attempted = 0;
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        long due = (long)(clock.Elapsed.TotalSeconds * rate);
        if (attempted >= due) { Thread.Sleep(1); continue; }
        if (zone.Post(work)) Interlocked.Increment(ref accepted);
        else Interlocked.Increment(ref rejected);
        ++attempted;
    }
}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
await Task.WhenAll(tasks);
ZoneStats live = zone.GetStats();
double elapsed = clock.Elapsed.TotalSeconds;
zone.Stop();
ZoneStats final = zone.GetStats();
Console.WriteLine($"seconds={elapsed:F3} accepted={accepted} rejected={rejected} completed={completed} acceptedPerSecond={accepted / elapsed:F1}");
Console.WriteLine($"ticks={live.TickCount} skipped={live.SkippedTicks} overrun={live.OverrunTicks} peakPending={live.PeakPendingJobs} pendingBeforeStop={live.PendingJobs} pendingAfterStop={final.PendingJobs} inboxTimeLimited={live.InboxTimeLimitedTicks} allocatedBytes={live.TickAllocatedBytes}");
Console.WriteLine($"avgTickUs={(live.TickCount == 0 ? 0 : (double)live.TotalTickUs / live.TickCount):F1} maxTickUs={live.MaxTickUs}");
Console.WriteLine("tickBuckets=" + string.Join(",", live.TickBuckets ?? Array.Empty<ulong>()));
return accepted == completed && final.PendingJobs == 0 ? 0 : 1;

bool Read(int index, int fallback, int min, int max, out int value)
{
    value = fallback;
    return index >= args.Length || (int.TryParse(args[index], out value) && value >= min && value <= max);
}
