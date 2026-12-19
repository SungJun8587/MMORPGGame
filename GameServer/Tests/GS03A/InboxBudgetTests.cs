using Game.ZoneCore;
using Xunit;

public sealed class InboxBudgetTests
{
    [Fact]
    public void TimeBudgetDefersJobsAndShutdownDrainsInOrder()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var zone = new Zone(new ZoneConfig { TickIntervalMs = 10, TimerResolutionMs = 0, MaxInboxWorkUs = 1000 });
        var order = new List<int>();
        Assert.True(zone.Start());
        try
        {
            Assert.True(zone.Post(_ => { entered.Set(); gate.Wait(); }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(zone.Post(_ => { order.Add(1); Thread.Sleep(20); }));
            Assert.True(zone.PostControl(_ => order.Add(2)));
            Assert.True(zone.Post(_ => order.Add(3)));
            gate.Set();
            Assert.True(SpinWait.SpinUntil(() => zone.GetStats().InboxTimeLimitedTicks > 0, TimeSpan.FromSeconds(5)));
        }
        finally { gate.Set(); zone.Stop(); }
        Assert.Equal(new[] { 1, 2, 3 }, order);
        Assert.Equal(0, zone.GetStats().PendingJobs);
        Assert.True(zone.GetStats().PeakPendingJobs >= 3);
    }

    [Fact]
    public void ConcurrentPostsRespectLimitAndControlBypassesIt()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var zone = new Zone(new ZoneConfig { TickIntervalMs = 1, TimerResolutionMs = 0, MaxInboxSize = 32, MaxJobsPerTick = 1 });
        int accepted = 0, executed = 0;
        Assert.True(zone.Start());
        try
        {
            Assert.True(zone.Post(_ => { entered.Set(); gate.Wait(); }));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Parallel.For(0, 256, _ => { if (zone.Post(z => Interlocked.Increment(ref executed))) Interlocked.Increment(ref accepted); });
            Assert.Equal(32, accepted);
            Assert.True(zone.PostControl(_ => Interlocked.Increment(ref executed)));
            Assert.Equal(33, zone.GetStats().PendingJobs);
        }
        finally { gate.Set(); zone.Stop(); }
        Assert.Equal(33, executed);
        Assert.Equal(0, zone.GetStats().PendingJobs);
        Assert.Equal(224UL, zone.GetStats().RejectedJobs);
    }
}
