using Core.Net;
using Xunit;
namespace Core.Tests;
public sealed class NetworkRateSamplerTests
{
    [Fact] public void RatesUseActualIntervalAndResetOnCounterRegression()
    {
        var sampler = new NetworkRateSampler();
        Assert.False(sampler.TrySample(1000, default, 0, out _));
        Assert.False(sampler.TrySample(1000, default, 0, out _));
        var c = new NetworkCounters(0,0,0,2000,4000,0,0);
        Assert.True(sampler.TrySample(3000,c,100,out var r));
        Assert.Equal(1000d,r.ReceiveBytesPerSecond); Assert.Equal(2000d,r.SendBytesPerSecond); Assert.Equal(50d,r.PacketsPerSecond);
        Assert.True(sampler.TrySample(4000,c,100,out r)); Assert.Equal(0d,r.ReceiveBytesPerSecond); Assert.Equal(1000d,r.PeakReceiveBytesPerSecond);
        Assert.False(sampler.TrySample(5000,default,0,out _));
    }
    [Fact] public void HistogramUsesUpperBucketBounds()
    {
        var h = new PacketLatencyHistogram(); Assert.Equal(0L,h.Snapshot().Count);
        for(int i=0;i<95;i++) h.RecordMicroseconds(11);
        for(int i=0;i<4;i++) h.RecordMicroseconds(501);
        h.RecordMicroseconds(2000000);
        var s=h.Snapshot(); Assert.Equal(100L,s.Count); Assert.Equal(25L,s.P50Us); Assert.Equal(25L,s.P95Us); Assert.Equal(1000L,s.P99Us);
    }
}
