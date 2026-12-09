using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Core.Net;
using Core.Util;
using Xunit;

namespace Core.Tests;

public sealed class ServiceCloseTests
{
    private sealed class CallbackSession : Session
    {
        private readonly Action? _onRecv;
        public CallbackSession(Action? onRecv = null) => _onRecv = onRecv;
        protected override int OnRecv(ReadOnlySpan<byte> buffer) { _onRecv?.Invoke(); return buffer.Length; }
    }

    private sealed class CallbackTlsSession : TlsSession
    {
        private readonly Action? _onRecv;
        public CallbackTlsSession(Action? onRecv = null) => _onRecv = onRecv;
        protected override int OnRecv(ReadOnlySpan<byte> buffer) { _onRecv?.Invoke(); return buffer.Length; }
    }

    private static IPEndPoint AnyLoopback() => new(IPAddress.Loopback, 0);

    private static X509Certificate2 MakeCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 temporary = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        return new X509Certificate2(temporary.Export(X509ContentType.Pfx));
    }

    private static bool CanConnect(IPEndPoint? endPoint)
    {
        if (endPoint == null) return false;
        using var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try { socket.Connect(endPoint); return true; }
        catch (SocketException) { return false; }
    }

    private static void Race(int i, Action start, Action close)
    {
        using var go = new Barrier(2);
        var closer = new Thread(() => { go.SignalAndWait(); Thread.SpinWait(i % 40 * 50); close(); });
        closer.Start();
        go.SignalAndWait();
        start();
        closer.Join();
    }

    [Fact]
    public void TcpCloseRacingStartLeavesNoListener()
    {
        for (int i = 0; i < 400; i++)
        {
            var server = new ServerService(AnyLoopback(), () => new CallbackSession());
            Race(i, () => server.Start(), () => server.Close(3000));
            Assert.False(CanConnect(server.LocalEndPoint));
        }
    }

    [Fact]
    public void TlsCloseRacingStartLeavesNoListener()
    {
        using X509Certificate2 certificate = MakeCertificate();
        for (int i = 0; i < 400; i++)
        {
            var server = new TlsServerService(AnyLoopback(), () => new CallbackTlsSession(), new TlsServiceOptions { ServerCertificate = certificate });
            Race(i, () => { try { server.Start(); } catch (ObjectDisposedException) { } }, () => server.Close(3000));
            Assert.False(CanConnect(server.LocalEndPoint));
        }
    }

    [Fact]
    public void LocalEndPointStaysReadableAfterClose()
    {
        var tcp = new ServerService(AnyLoopback(), () => new CallbackSession());
        Assert.True(tcp.Start());
        IPEndPoint tcpEndPoint = tcp.LocalEndPoint!;
        Assert.True(tcp.Close(3000));
        Assert.Equal(tcpEndPoint, tcp.LocalEndPoint);

        var udp = new DelegateUdpService(AnyLoopback(), (_, _) => { });
        udp.Start();
        IPEndPoint udpEndPoint = udp.LocalEndPoint!;
        Assert.True(udp.Close(3000));
        Assert.Equal(udpEndPoint, udp.LocalEndPoint);
    }

    [Fact]
    public async Task TcpCloseInsideReceiveCallbackDoesNotWaitForItself()
    {
        var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerService? server = null;
        server = new ServerService(AnyLoopback(), () => new CallbackSession(() =>
        {
            long started = Environment.TickCount64;
            server!.Close(10_000);
            done.TrySetResult(Environment.TickCount64 - started);
        }));
        Assert.True(server.Start());
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(server.LocalEndPoint!);
        client.Send(new byte[] { 1 });
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromSeconds(30)) < 3000);
        Assert.True(server.Close(5000));
    }

    [Fact]
    public async Task TlsCloseInsideReceiveCallbackDoesNotWaitForItself()
    {
        using X509Certificate2 certificate = MakeCertificate();
        var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        TlsServerService? server = null;
        server = new TlsServerService(AnyLoopback(), () => new CallbackTlsSession(() =>
        {
            long started = Environment.TickCount64;
            server!.Close(10_000);
            done.TrySetResult(Environment.TickCount64 - started);
        }), new TlsServiceOptions { ServerCertificate = certificate });
        server.Start();
        using var client = new TcpClient();
        client.Connect(server.LocalEndPoint!);
        using var ssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        ssl.AuthenticateAsClient("localhost");
        ssl.Write(new byte[] { 1 });
        ssl.Flush();
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromSeconds(30)) < 3000);
        Assert.True(server.Close(5000));
    }

    [Fact]
    public void FailedSessionFactoryReleasesClientSlot()
    {
        var server = new ServerService(AnyLoopback(), () => new CallbackSession());
        Assert.True(server.Start());
        int calls = 0;
        var client = new ClientService(server.LocalEndPoint!, () =>
        {
            if (++calls == 1) throw new InvalidOperationException("factory");
            return new CallbackSession();
        }, new NetServiceOptions { MaxSessionCount = 1 });
        Assert.Throws<InvalidOperationException>(() => client.ConnectOneMoreSession());
        Assert.True(client.ConnectOneMoreSession());
        Assert.True(client.Close(3000));
        Assert.True(server.Close(3000));
    }

    [Fact]
    public void FlushReturnsWhenWriterThreadHasStopped()
    {
        var worker = new WriteBehindWorker<int, int>("flush-test",
            (_, _) => throw new IOException("down"), (_, _, _) => throw new IOException("down"),
            flushIntervalMs: 10, shutdownTimeoutMs: 100, isOutage: _ => true);
        worker.Enqueue(1, 1);
        worker.Dispose();
        Assert.True(SpinWait.SpinUntil(() => worker.IsStopped, 5000));
        long started = Environment.TickCount64;
        Assert.False(worker.Flush(10_000));
        Assert.True(Environment.TickCount64 - started < 3000);
    }

    [Fact]
    public void ThrowingOutageClassifierDoesNotKillWriter()
    {
        using var worker = new WriteBehindWorker<int, int>("outage-test",
            (_, _) => throw new IOException("batch"), (_, _, _) => { },
            flushIntervalMs: 10, isOutage: _ => throw new InvalidOperationException("classifier"));
        worker.Enqueue(1, 1);
        Assert.True(worker.Flush(5000));
        Assert.Equal(1L, worker.Saved);
        Assert.False(worker.IsStopped);
    }
}
