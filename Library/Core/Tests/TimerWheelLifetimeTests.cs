using Core.Util;
using Xunit;

namespace Core.Tests;

public class TimerWheelLifetimeTests
{
    [Fact]
    public void ClearInvalidatesHandlesAndAllowsReuse()
    {
        var wheel = new TimerWheel(0);
        int fired = 0;
        var handles = new TimerHandle[4096];
        for (int i = 0; i < handles.Length; i++)
            handles[i] = wheel.Schedule(100000, () => fired++);
        wheel.Clear();
        wheel.Clear();
        Assert.Equal(0, wheel.Count);
        var fresh = wheel.Schedule(10, () => fired++);
        foreach (var handle in handles)
            Assert.False(wheel.Cancel(handle));
        Assert.Equal(1, wheel.Advance(10));
        Assert.Equal(1, fired);
        Assert.False(wheel.Cancel(fresh));
        Assert.Equal(0, wheel.Advance(100000));
    }

    [Fact]
    public void ClearInsideRepeatingCallbackCancelsDetachedSlot()
    {
        var wheel = new TimerWheel(0);
        int fired = 0;
        wheel.Schedule(10, () => fired += 100);
        var repeating = wheel.ScheduleRepeating(10, () =>
        {
            fired++;
            wheel.Clear();
            wheel.Schedule(10, () => fired++);
        });
        Assert.Equal(1, wheel.Advance(10));
        Assert.Equal(1, fired);
        Assert.False(wheel.Cancel(repeating));
        Assert.Equal(1, wheel.Count);
        Assert.Equal(1, wheel.Advance(20));
        Assert.Equal(2, fired);
        Assert.Equal(0, wheel.Count);
        Assert.Equal(0, wheel.Advance(100));
    }
}
