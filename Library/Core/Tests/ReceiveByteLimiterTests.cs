using Core.Net;
using Xunit;

namespace Core.Tests;
public sealed class ReceiveByteLimiterTests
{
    [Fact]
    public void BurstAndFractionalRefill()
    {
        var limiter = new ReceiveByteLimiter(4096, 0);
        Assert.True(limiter.TryAcquire(4096, 0));
        Assert.False(limiter.TryAcquire(1, 0));
        Assert.True(limiter.TryAcquire(2048, 500));
        Assert.False(limiter.TryAcquire(1, 500));
        Assert.True(limiter.TryAcquire(2048, 1000));
    }

    [Fact]
    public void IdleRefillIsBoundedAndRejectedPacketDoesNotSpendTokens()
    {
        var limiter = new ReceiveByteLimiter(100, 0);
        Assert.False(limiter.TryAcquire(101, 100000));
        Assert.True(limiter.TryAcquire(100, 100000));
        Assert.False(limiter.TryAcquire(1, 99999));
        Assert.True(limiter.TryAcquire(1, 100010));
    }

    [Fact]
    public void DisabledAndMaximumRateAreSafe()
    {
        Assert.True(new ReceiveByteLimiter(0, 0).TryAcquire(int.MaxValue, 0));
        var limiter = new ReceiveByteLimiter(uint.MaxValue, 0);
        Assert.True(limiter.TryAcquire(int.MaxValue, long.MaxValue));
        Assert.True(limiter.TryAcquire(int.MaxValue, long.MaxValue));
        Assert.False(limiter.TryAcquire(2, long.MaxValue));
    }
}
