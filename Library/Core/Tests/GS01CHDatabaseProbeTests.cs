using Core.Data;
using Core.Redis;
using Core.Util;
using MySqlConnector;
using Xunit;
using Xunit.Abstractions;

namespace Core.Tests;

// Opt-in only. No tables, migrations, writes, keys, SCRIPT FLUSH, or production database mutation.
public sealed class GS01CHDatabaseProbeTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    [Trait("Category", "GS01CHDbProbe")]
    [Trait("Category", "Integration")]
    public async Task MySqlSelectAndRecurringPoolDispose()
    {
        string cs = Environment.GetEnvironmentVariable("GS01CH_MYSQL")
            ?? throw new InvalidOperationException("Set GS01CH_MYSQL to a dedicated test database.");
        var builder = new MySqlConnectionStringBuilder(cs)
        {
            MaximumPoolSize = 4, ConnectionTimeout = 5, DefaultCommandTimeout = 5
        };
        if (!builder.Database.Contains("test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GS01CH requires a database whose name contains 'test'.");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        for (int round = 0; round < 5; ++round)
        {
            long allocatedBefore = GC.GetTotalAllocatedBytes(true);
            // Isolate the metrics registry; recurring creation must not pollute the global registry.
            using var db = new MySqlDb(builder.ConnectionString,
                metrics: new DbMetrics(new MetricRegistry(), slowMs: 0), name: "gs01ch");
            var tasks = Enumerable.Range(0, 4).Select(async _ =>
            {
                for (int i = 0; i < 8; ++i)
                {
                    int value = await db.ExecuteOnceAsync("gs01ch_select", async (conn, ct) =>
                    {
                        await using var cmd = new MySqlCommand("SELECT 1", conn);
                        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
                    }, cts.Token);
                    Assert.Equal(1, value);
                }
            });
            await Task.WhenAll(tasks).WaitAsync(Timeout, cts.Token);
            Assert.Equal(32L, db.Metrics.Ops);
            Assert.Equal(0L, db.Metrics.Errors);
            db.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => db.OpenAsync(default));
            output.WriteLine($"MySQL round={round + 1}; queries=32; allocatedBytes={GC.GetTotalAllocatedBytes(true) - allocatedBefore}");
        }
    }

    [Fact]
    [Trait("Category", "GS01CHDbProbe")]
    [Trait("Category", "Integration")]
    public async Task RedisPingAndRecurringPoolDispose()
    {
        string host = Environment.GetEnvironmentVariable("GS01CH_REDIS_HOST")
            ?? throw new InvalidOperationException("Set GS01CH_REDIS_HOST to an isolated test Redis.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("GS01CH_REDIS_PORT") ?? "6379");
        string user = Environment.GetEnvironmentVariable("GS01CH_REDIS_USER") ?? "";
        string password = Environment.GetEnvironmentVariable("GS01CH_REDIS_PASSWORD") ?? "";
        for (int round = 0; round < 5; ++round)
        {
            long allocatedBefore = GC.GetTotalAllocatedBytes(true);
            var queue = new JobQueue();
            try
            {
                using var service = new RedisService(queue);
                Assert.True(service.Init(new[] { new RedisNode(1, host, port, UserId: user, Password: password) }, 2));
                var tasks = Enumerable.Range(0, 32).Select(_ => service.SendCommandAsync(new[] { "PING" }));
                RedisValue[] replies = await Task.WhenAll(tasks).WaitAsync(Timeout);
                Assert.All(replies, r => { Assert.Equal(RedisType.SimpleString, r.Type); Assert.Equal("PONG", r.StrVal); });
                service.Dispose();
                RedisValue stopped = await service.SendCommandAsync(new[] { "PING" }).WaitAsync(Timeout);
                Assert.Equal(RedisType.Error, stopped.Type);
                Assert.False(service.Subscribe("gs01ch:unused", (_, _) => { }));
                output.WriteLine($"Redis round={round + 1}; pings=32; allocatedBytes={GC.GetTotalAllocatedBytes(true) - allocatedBefore}");
            }
            finally { queue.Close(true); }
        }
    }
}
