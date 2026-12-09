using System.Net;
using System.Net.Sockets;
using Core.Net;
using Core.Redis;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class ShutdownContractTests
{
    private sealed class FlakyStore
    {
        public volatile bool Down = true;
        public int Calls, Saved;

        public WriteBehindWorker<int, int> CreateWorker(int maxAttempts = 5) => new("probe",
            (batch, _) => { Write(); Interlocked.Add(ref Saved, batch.Count); },
            (_, _, _) => { Write(); Interlocked.Increment(ref Saved); },
            flushIntervalMs: 20, maxAttempts: maxAttempts, shutdownTimeoutMs: 3000, retryBackoffMs: 20000, maxBackoffMs: 20000);

        private void Write()
        {
            Interlocked.Increment(ref Calls);
            if (Down) throw new IOException("down");
        }

        // 첫 저장이 실패해 백오프에 들어갈 때까지 기다린다(묶음 1회 + 건별 1회).
        public void WaitForBackoff() => Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref Calls) >= 2, 5000));
    }

    [Fact]
    public void FlushSavesToRecoveredStoreDuringBackoff()
    {
        var store = new FlakyStore();
        using var worker = store.CreateWorker();
        worker.Enqueue(1, 1);
        store.WaitForBackoff();
        store.Down = false;
        Assert.True(worker.Flush(3000));
        Assert.Equal(1, store.Saved);
    }

    [Fact]
    public void DisposeSavesToRecoveredStoreDuringBackoff()
    {
        var store = new FlakyStore();
        var worker = store.CreateWorker();
        worker.Enqueue(1, 1);
        store.WaitForBackoff();
        store.Down = false;
        worker.Dispose();
        Assert.Equal(1, store.Saved);
        Assert.Equal(0, worker.Pending);
    }

    [Fact]
    public void FailedProbesDoNotConsumeAttempts()
    {
        var store = new FlakyStore();
        using var worker = store.CreateWorker(maxAttempts: 2);
        worker.Enqueue(1, 1);
        store.WaitForBackoff();
        Assert.False(worker.Flush(2500));
        Assert.Equal(1, worker.Pending);
        Assert.InRange(Volatile.Read(ref store.Calls), 3, 6);     // 확인 저장은 1초 간격
        store.Down = false;
        Assert.True(worker.Flush(3000));
        Assert.Equal(1, store.Saved);
    }

    private sealed class SlowConnect : Session
    {
        public volatile bool InConnected, Overlapped;
        public readonly ManualResetEventSlim Disconnected = new();

        protected override void OnConnected()
        {
            InConnected = true;
            Task.Run(() => Disconnect());
            SpinWait.SpinUntil(() => !IsConnected, 5000);
            Thread.Sleep(100);
            InConnected = false;
        }

        protected override void OnDisconnected(CloseReason reason)
        {
            if (InConnected) Overlapped = true;
            Disconnected.Set();
        }

        protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length;
    }

    [Fact]
    public async Task OnDisconnectedWaitsForOnConnected()
    {
        var session = new SlowConnect();
        using var server = new ServerService(new IPEndPoint(IPAddress.Loopback, 0), () => session);
        Assert.True(server.Start());
        using var client = new TcpClient();
        client.Connect(server.LocalEndPoint!);
        Assert.True(session.Disconnected.Wait(5000));
        Assert.False(session.Overlapped);
        Assert.True(await server.CloseAsync(5000));
    }

    private sealed class PongSender : IRedisCommandSender
    {
        public short DefaultNodeId => 1;
        public bool SendCommand(IReadOnlyList<string> args, RedisCallback? callback)
        {
            callback?.Invoke(RedisHelper.MakeError("pong"));
            return true;
        }
        public bool SendCommand(short nodeId, IReadOnlyList<string> args, RedisCallback? callback) => SendCommand(args, callback);
    }

    [Fact]
    public void RetryResultIsDeliveredOnJobQueue()
    {
        var queue = new JobQueue();
        using var gate = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        Assert.True(queue.Push(() => gate.Wait(5000)));
        RedisRetry.SendCommandWithRetry(new PongSender(), queue, null, new[] { "PING" }, 0, 0, _ => done.Set());
        Assert.False(done.Wait(300));       // 큐가 앞 작업에 묶여 있는 동안에는 실행되지 않는다
        gate.Set();
        Assert.True(done.Wait(5000));
        queue.Close(true);
    }

    private sealed class HeldSender : IRedisCommandSender
    {
        public short DefaultNodeId => 1;
        public readonly List<string> Sent = new();
        public RedisCallback? Held;

        public bool SendCommand(IReadOnlyList<string> args, RedisCallback? callback)
        {
            lock (Sent) Sent.Add(args[0]);
            if (args[0] != "DEL") Held = callback;
            return true;
        }
        public bool SendCommand(short nodeId, IReadOnlyList<string> args, RedisCallback? callback) => SendCommand(args, callback);
        public string[] Commands() { lock (Sent) return Sent.ToArray(); }
    }

    [Fact]
    public async Task HeartbeatStopDeletesOnlyAfterInflightRegistration()
    {
        var sender = new HeldSender();
        var heartbeat = new RedisServerHeartbeat(sender, "hb", "1", "1", 1);
        Assert.True(heartbeat.Start(60, 30));
        Task stop = Task.Run(heartbeat.Stop);
        await Task.Delay(300);
        Assert.False(stop.IsCompleted);
        Assert.Equal(new[] { "EVALSHA" }, sender.Commands());
        sender.Held!(RedisHelper.MakeError("NOSCRIPT No matching script"));      // 정지 중에는 다시 보내지 않는다
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "EVALSHA", "DEL" }, sender.Commands());
    }

    [Fact]
    public void HeartbeatResendsScriptWhileRunning()
    {
        var sender = new HeldSender();
        using var heartbeat = new RedisServerHeartbeat(sender, "hb", "1", "2", 1);
        Assert.True(heartbeat.Start(60, 30));
        sender.Held!(RedisHelper.MakeError("NOSCRIPT No matching script"));
        Assert.True(SpinWait.SpinUntil(() => sender.Commands().Length == 2, 5000));
        Assert.Equal("EVAL", sender.Commands()[1]);
        sender.Held!(RedisHelper.MakeError("done"));
    }
}
