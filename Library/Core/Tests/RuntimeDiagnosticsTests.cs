using Core.Net;
using Xunit;
namespace Core.Tests;
public sealed class RuntimeDiagnosticsTests
{
    [Fact] public void RatesUseElapsedTimeAndProcessorCount()
    {
        var s = new RuntimeRateSampler();
        Assert.False(s.TrySample(new(1000, 0, 100, 1, 2, 3, 10), 4, out _));
        Assert.True(s.TrySample(new(3000, 20000000, 4100, 3, 3, 3, 50), 4, out var r));
        Assert.Equal(25d, r.CpuPercent);
        Assert.Equal(2000d, r.AllocationBytesPerSecond);
        Assert.Equal(2, r.Gen0Delta); Assert.Equal(1, r.Gen1Delta); Assert.Equal(0, r.Gen2Delta);
        Assert.Equal(20d, r.CompletedWorkItemsPerSecond);
    }
    [Fact] public void DuplicateAndRegressedSamplesAreIgnored()
    {
        var s = new RuntimeRateSampler();
        Assert.False(s.TrySample(new(1000, 10, 10, 1, 1, 1, 10), 1, out _));
        Assert.False(s.TrySample(new(1000, 20, 20, 2, 2, 2, 20), 1, out _));
        Assert.False(s.TrySample(new(2000, 0, 0, 0, 0, 0, 0), 1, out _));
        Assert.True(s.TrySample(new(3000, 0, 100, 0, 0, 0, 0), 1, out var r));
        Assert.Equal(100d, r.AllocationBytesPerSecond);
        Assert.False(s.TrySample(new(2500, 0, 100, 0, 0, 0, 0), 1, out _));
    }
}
