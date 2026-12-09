using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Core.Net;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class LifecycleEdgeTests
{
    private static IPEndPoint AnyLoopback() => new(IPAddress.Loopback, 0);

    [Fact]
    public void UdpCloseRacingStartLeavesNoOpenSocket()
    {
        FieldInfo socketField = typeof(UdpService).GetField("_socket", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (int i = 0; i < 400; i++)
        {
            var udp = new DelegateUdpService(AnyLoopback(), (_, _) => { });
            using var go = new Barrier(2);
            bool drained = false;
            int spins = i % 200 * 50;
            var closer = new Thread(() => { go.SignalAndWait(); Thread.SpinWait(spins); drained = udp.Close(3000); });
            closer.Start();
            go.SignalAndWait();
            try { udp.Start(); }
            catch (ObjectDisposedException) { }
            closer.Join();
            Assert.True(drained);
            var socket = (Socket?)socketField.GetValue(udp);
            Assert.True(socket == null || socket.SafeHandle.IsClosed);
        }
    }

    [Fact]
    public void UdpStartCanBeRetriedAfterBindFailure()
    {
        var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        blocker.Bind(AnyLoopback());
        using var udp = new DelegateUdpService((IPEndPoint)blocker.LocalEndPoint!, (_, _) => { });
        Assert.ThrowsAny<SocketException>(() => udp.Start());
        blocker.Dispose();
        udp.Start();
        Assert.Throws<InvalidOperationException>(() => udp.Start());
        Assert.True(udp.Close(3000));
    }

    [Fact]
    public void UdpCloseInsideReceiveCallbackDoesNotWaitForItself()
    {
        DelegateUdpService? udp = null;
        using var done = new ManualResetEventSlim();
        long elapsed = -1;
        udp = new DelegateUdpService(AnyLoopback(), (_, _) =>
        {
            long started = Environment.TickCount64;
            udp!.Close(10_000);
            elapsed = Environment.TickCount64 - started;
            done.Set();
        });
        udp.Start();
        using (var client = new UdpClient())
            client.Send(new byte[] { 1 }, 1, udp.LocalEndPoint!);
        Assert.True(done.Wait(15_000));
        Assert.True(elapsed < 5000);
        Assert.True(udp.Close(3000));
    }

    [Fact]
    public void SlowProbeResultStillMovesTheCircuit()
    {
        long now = 0;
        var breaker = new CircuitBreaker(1, 100, () => now);
        Assert.True(breaker.TryAllow(out var first));
        breaker.OnFailure(first);

        // 지난 시험 호출의 실패도 다시 연다
        now = 100;
        Assert.True(breaker.TryAllow(out var slow));
        now = 250;
        Assert.True(breaker.TryAllow(out var next));
        breaker.OnFailure(slow);
        Assert.Equal(CircuitState.Open, breaker.State);
        breaker.OnSuccess(next);                 // 다시 열린 뒤의 이전 구간 결과는 무시한다
        Assert.Equal(CircuitState.Open, breaker.State);

        // 지난 시험 호출의 중립 결과는 진행 중인 시험 자리를 비우지 않는다
        now = 350;
        Assert.True(breaker.TryAllow(out slow));
        now = 500;
        Assert.True(breaker.TryAllow(out next));
        breaker.OnNeutral(slow);
        Assert.False(breaker.TryAllow(out _));

        // 지난 시험 호출의 성공도 닫는다
        now = 650;
        Assert.True(breaker.TryAllow(out var newest));
        breaker.OnSuccess(next);
        Assert.Equal(CircuitState.Closed, breaker.State);
        breaker.OnFailure(newest);               // 닫힌 뒤에 도착한 시험 결과는 무시한다
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void TokenBucketReportsUnreachableCost()
    {
        var bucket = new TokenBucket(5, 1, 0);
        Assert.Equal(-1L, bucket.WaitMs(0, 10));
        Assert.Equal(0L, bucket.WaitMs(0, 5));
        Assert.True(bucket.TryTake(0, 5));
        Assert.Equal(5000L, bucket.WaitMs(0, 5));
    }

    [Fact]
    public void MiniJsonReportsLoneSurrogateAsItsOwnException()
    {
        Assert.Throws<MiniJsonException>(() => MiniJson.Parse("{\"a\":\"\\ud800\"}"));
        Assert.Throws<MiniJsonException>(() => MiniJson.Parse("{\"\\udc00\":1}"));
        Assert.True(LogManager.Instance.Dropped >= 0);
    }
}
