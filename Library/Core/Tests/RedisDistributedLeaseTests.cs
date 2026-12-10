using Core.Redis;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class RedisDistributedLeaseTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentAcquisitionAndStaleRelease()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            using var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            string key = "core:test:lease:" + Guid.NewGuid().ToString("N");
            var a = new RedisDistributedLease(service, key);
            var b = new RedisDistributedLease(service, key);
            var results = await Task.WhenAll(a.AcquireAsync(), b.AcquireAsync());
            Assert.Single(results, x => x == RedisLeaseResult.Granted);
            Assert.Single(results, x => x == RedisLeaseResult.Rejected);
            var winner = results[0] == RedisLeaseResult.Granted ? a : b;
            var loser = ReferenceEquals(winner, a) ? b : a;
            Assert.True(winner.IsLocallyValid);
            Assert.Equal(RedisLeaseResult.Rejected, await loser.ReleaseAsync());
            Assert.Equal(RedisLeaseResult.Granted, await winner.RenewAsync());
            Assert.Equal(RedisLeaseResult.Granted, await winner.ReleaseAsync());
            Assert.False(winner.IsLocallyValid);
            var next = new RedisDistributedLease(service, key);
            Assert.Equal(RedisLeaseResult.Granted, await next.AcquireAsync());
            Assert.Equal(RedisLeaseResult.Rejected, await winner.ReleaseAsync());
            Assert.Equal(RedisLeaseResult.Granted, await next.RenewAsync());
            Assert.Equal(RedisLeaseResult.Granted, await next.ReleaseAsync());
        }
        finally { queue.Close(true); }
    }
}
