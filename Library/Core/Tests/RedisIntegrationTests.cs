using Core.Redis;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class RedisIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedNonceCanOnlyBeConsumedOnce()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            using var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            string prefix = "core:test:" + Guid.NewGuid().ToString("N") + ":";
            var first = new RedisNonceStore(service, prefix);
            var second = new RedisNonceStore(service, prefix);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var results = await Task.WhenAll(first.TryUseAsync("nonce", now + 30000, now, default).AsTask(), second.TryUseAsync("nonce", now + 30000, now, default).AsTask());
            Assert.Single(results, x => x == NonceUseResult.Accepted);
            Assert.Single(results, x => x == NonceUseResult.Rejected);
        }
        finally { queue.Close(true); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NonceWaitInsideJobQueueAndDisposedServiceContracts()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            Assert.Throws<ArgumentException>(() => service.SendCommand(Array.Empty<string>(), null));

            var store = new RedisNonceStore(service, "core:test:" + Guid.NewGuid().ToString("N") + ":");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var done = new TaskCompletionSource<NonceUseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(queue.Push(() => done.SetResult(store.TryUseAsync("nonce", now + 30000, now, default).AsTask().GetAwaiter().GetResult())));
            Assert.Equal(NonceUseResult.Accepted, await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));

            service.Dispose();
            Assert.False(service.Subscribe("core:test:channel", (_, _) => { }));
        }
        finally { queue.Close(true); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void HeartbeatStopRemovesKeyEvenWithoutCachedScript()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            using var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            string name = "core:test:" + Guid.NewGuid().ToString("N");
            using var stopped = new ManualResetEventSlim();
            // JobQueue 작업 안에서 시작/정지해도 대기가 큐에 의존하지 않는다.
            Assert.True(queue.Push(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    service.SendCommandAsync(new[] { "SCRIPT", "FLUSH" }).GetAwaiter().GetResult();
                    var heartbeat = new RedisServerHeartbeat(service, name, "1", i.ToString(), 1);
                    heartbeat.Start(60, 30);
                    heartbeat.Stop();
                }
                stopped.Set();
            }));
            Assert.True(stopped.Wait(15000));
            Thread.Sleep(500);
            for (int i = 0; i < 20; i++)
                Assert.Equal(0L, service.SendCommandAsync(new[] { "EXISTS", name + ":1:" + i }).GetAwaiter().GetResult().Int64Val);
        }
        finally { queue.Close(true); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void HeartbeatCanBeStoppedFromItsSessionCountProvider()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            using var service = new RedisService(queue);
            Assert.True(service.Init(new[] { new RedisNode(1, host, port) }, 2));
            string name = "core:test:" + Guid.NewGuid().ToString("N");
            var heartbeat = new RedisServerHeartbeat(service, name, "1", "1", 1);
            using var returned = new ManualResetEventSlim();
            bool armed = false;
            heartbeat.SetSessionCountProvider(() =>
            {
                if (Volatile.Read(ref armed))
                {
                    heartbeat.Stop();
                    returned.Set();
                }
                return 0;
            });
            Assert.True(heartbeat.Start(10, 1));
            Volatile.Write(ref armed, true);
            Assert.True(returned.Wait(10000));
            Thread.Sleep(500);
            Assert.Equal(0L, service.SendCommandAsync(new[] { "EXISTS", name + ":1:1" }).GetAwaiter().GetResult().Int64Val);

            // 첫 등록의 콜백에서 정지하면 시작하지 않는다
            Assert.False(heartbeat.Start(10, 1));
            Volatile.Write(ref armed, false);
            Assert.True(heartbeat.Start(10, 1));
            heartbeat.Stop();
        }
        finally { queue.Close(true); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void SubscriberShutdownRacingInitStopsCleanly()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var queue = new JobQueue();
        try
        {
            for (int i = 0; i < 100; i++)
            {
                using var subscriber = new RedisSubscriber(queue);
                var closer = new Thread(() =>
                {
                    for (int k = 0; k < 2000; k++) { subscriber.Shutdown(); Thread.Yield(); }
                });
                closer.Start();
                subscriber.Init(host, port);
                Assert.True(closer.Join(10000));
                subscriber.Shutdown();
                Assert.False(subscriber.Subscribe("core:test:channel", (_, _) => { }));
            }
        }
        finally { queue.Close(true); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CommandRacingPoolClearIsRejected()
    {
        string host = Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") ?? throw new InvalidOperationException("Set CORE_TEST_REDIS_HOST for integration tests.");
        ushort port = ushort.Parse(Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") ?? "6379");
        var pool = new RedisConnectionPool();
        Assert.True(pool.Init(host, port, 0, 1));
        object gate = typeof(RedisConnectionPool).GetField("_lock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(pool)!;
        Thread.Sleep(500);              // 재연결 스레드가 대기 상태로 들어간 뒤 락을 잡는다
        int callbacks = 0;
        bool accepted = false;
        var sender = new Thread(() => accepted = pool.SendCommand(new[] { "PING" }, _ => Interlocked.Increment(ref callbacks)));
        lock (gate)
        {
            sender.Start();
            Assert.True(SpinWait.SpinUntil(() => (sender.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000));
            pool.Dispose();             // 초기화 검사를 지난 호출이 락 앞에 있는 동안 풀을 비운다
        }
        Assert.True(sender.Join(5000));
        Assert.False(accepted);
        Assert.Equal(0, callbacks);
    }
}
