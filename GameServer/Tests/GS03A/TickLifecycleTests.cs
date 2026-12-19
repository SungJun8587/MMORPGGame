using Game.ZoneCore;
using Xunit;

public sealed class TickLifecycleTests
{
    private sealed class StopDuringUpdate : Zone
    {
        public int Updates;
        public StopDuringUpdate() : base(new ZoneConfig { TickIntervalMs = 1, MaxCatchUpTicks = 5, TimerResolutionMs = 0 }) { }
        protected override void OnUpdate(uint dtMs)
        {
            Interlocked.Increment(ref Updates);
            Thread.Sleep(30); // Ensure more ticks become due before stop.
            Stop();
        }
    }

    [Fact]
    public void StopDuringCatchUpDoesNotRunAnotherTick()
    {
        using var zone = new StopDuringUpdate();
        Assert.True(zone.Start());
        Assert.True(SpinWait.SpinUntil(() => !zone.IsRunning, TimeSpan.FromSeconds(5)));
        zone.Stop();
        Assert.Equal(1, zone.Updates);
        Assert.Equal(1UL, zone.GetStats().TickCount);
        Assert.Equal(0UL, zone.GetStats().SkippedTicks);
        Assert.Equal(1UL, zone.NowMs);
    }

    [Fact]
    public void LongTickIntervalCanBeInterruptedByStop()
    {
        using var zone = new Zone(new ZoneConfig { TickIntervalMs = uint.MaxValue, TimerResolutionMs = 0 });
        Assert.True(zone.Start());
        var stop = Task.Run(zone.Stop);
        Assert.True(stop.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0UL, zone.GetStats().TickCount);
    }
}
