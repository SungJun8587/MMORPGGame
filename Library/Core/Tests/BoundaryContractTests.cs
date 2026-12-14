using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Core.Gfx;
using Core.Net;
using Core.Redis;
using Core.Ui;
using Core.Util;
using Xunit;

namespace Core.Tests;

/// <summary>경계 조건의 계약: 종료/취소, 콜백 예외, 잘못된 입력, 손상된 파일.</summary>
public class BoundaryContractTests
{
    // ---- Net

    private sealed class KickSession : TlsPacketSession
    {
        public static int Handled;
        protected override void OnRecvPacket(ReadOnlySpan<byte> packet) { Interlocked.Increment(ref Handled); Disconnect(); }
    }

    private sealed class TlsSink : TlsSession { protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length; }
    private sealed class Sink : Session { protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length; }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    private static TcpListener SilentServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var held = new List<TcpClient>();
        _ = Task.Run(async () =>
        {
            try { while (true) held.Add(await listener.AcceptTcpClientAsync()); }
            catch (Exception) { }
        });
        return listener;
    }

    private static ushort PortOf(TcpListener listener) => (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

    [Fact]
    public async Task TlsPacketSessionStopsAfterDisconnect()
    {
        KickSession.Handled = 0;
        using var cert = SelfSigned();
        using var server = new TlsServerService(new IPEndPoint(IPAddress.Loopback, 0), () => new KickSession(), new TlsServiceOptions { ServerCertificate = cert });
        server.Start();
        using var client = new TlsClientService(server.LocalEndPoint!, () => new TlsSink(),
            new TlsServiceOptions { TargetHost = "localhost", RemoteCertificateValidation = (_, _, _, _) => true });
        TlsSession peer = await client.ConnectAsync();

        var packets = new byte[12];
        for (int i = 0; i < 3; i++) PacketHeader.Write(packets.AsSpan(i * 4), 4, (ushort)i);
        peer.Send(packets);
        await Task.Delay(500);
        Assert.Equal(1, KickSession.Handled);
    }

    [Fact]
    public async Task TlsHandshakeHonorsCallerCancellation()
    {
        var listener = SilentServer();
        try
        {
            using var client = new TlsClientService((IPEndPoint)listener.LocalEndpoint, () => new TlsSink(),
                new TlsServiceOptions { TargetHost = "localhost", HandshakeTimeoutMs = 10_000 });
            using var cts = new CancellationTokenSource(200);
            Task connect = client.ConnectAsync(cts.Token);
            Assert.True(await Task.WhenAny(connect, Task.Delay(5000)) == connect);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task ClientCloseAbortsPendingConnect()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(0);
        var fill = new List<Socket>();
        for (int i = 0; i < 4; i++)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _ = socket.ConnectAsync(listener.LocalEndPoint!);
            fill.Add(socket);
            await Task.Delay(50);
        }

        var client = new ClientService((IPEndPoint)listener.LocalEndPoint!, () => new Sink());
        Task connect = client.ConnectAsync();
        await Task.Delay(100);
        bool pending = !connect.IsCompleted;    // 백로그가 차도 연결이 성립하는 OS 에서는 확인 대상이 없다
        bool closed = client.Close(3000);
        fill.ForEach(s => s.Dispose());
        if (!pending) return;

        Assert.True(closed);
        Assert.True(await Task.WhenAny(connect, Task.Delay(1000)) == connect);
        Assert.True(connect.IsFaulted);
    }

    [Fact]
    public void PingQualityRecoversAfterRecentLossLeavesWindow()
    {
        var meter = new PingMeter();
        meter.Begin(0);
        meter.Expire(PingMeter.TimeoutMs + 1);
        long now = 10_000;
        uint seq = meter.Begin(now);
        meter.OnPong(seq, now + 10);
        Assert.Equal(1, meter.Quality);
        for (int i = 0; i < PingMeter.Window; i++)
        {
            now += PingMeter.IntervalMs;
            meter.OnPong(meter.Begin(now), now + 10);
        }
        meter.Begin(now + PingMeter.IntervalMs);
        Assert.Equal(0, meter.Quality);
        Assert.Equal(1, meter.Lost);
    }

    // ---- Redis

    [Fact]
    public void ExpiredCommandCallbackExceptionIsContained()
    {
        var listener = SilentServer();
        try
        {
            using var pool = new RedisConnectionPool();
            Assert.True(pool.Init("127.0.0.1", PortOf(listener), 0, 1));
            pool.SendCommand(new[] { "PING" }, _ => { });
            using var called = new ManualResetEventSlim();
            pool.SendCommand(new[] { "PING" }, _ => { called.Set(); throw new InvalidOperationException("callback"); });
            Assert.True(called.Wait(8000));
            Thread.Sleep(200);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void NullArgumentDoesNotConsumeConnection()
    {
        var listener = SilentServer();
        try
        {
            using var pool = new RedisConnectionPool();
            Assert.True(pool.Init("127.0.0.1", PortOf(listener), 0, 1));
            Assert.Throws<ArgumentException>(() => pool.SendCommand(new[] { "SET", "k", null! }, null));
            RedisValue? result = null;
            using var done = new ManualResetEventSlim();
            pool.SendCommand(new[] { "PING" }, v => { result = v; done.Set(); });
            // 커넥션이 남아 있으면 전송되어 대기 만료(5초)가 아니라 명령 시간 초과(10초)로 끝난다.
            Assert.True(done.Wait(15_000));
            Assert.True(result!.StrVal != RedisConst.ErrPendingTimeout);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task AwaitedCommandCompletesWhenJobQueueIsClosed()
    {
        var listener = SilentServer();
        try
        {
            var jobs = new JobQueue();
            using var redis = new RedisService(jobs);
            Assert.True(redis.Init(new[] { new RedisNode(1, "127.0.0.1", PortOf(listener)) }, 1));
            jobs.Close();
            Task<RedisValue> task = redis.SendCommandAsync(new[] { "PING" });
            Assert.True(await Task.WhenAny(task, Task.Delay(15_000)) == task);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void OversizedReplyIsNotRetryable()
    {
        var parser = new RedisParser();
        parser.Feed(Encoding.ASCII.GetBytes($"*{RedisParser.MaxTotalValues}\r\n"));
        Assert.Equal(RedisParseResult.ProtocolError, parser.TryParse(out _));
        Assert.True(parser.LimitExceeded);
        Assert.False(RedisHelper.IsConnectionError(new RedisValue { Type = RedisType.Error, StrVal = RedisConst.ErrReplyTooLarge }));

        var broken = new RedisParser();
        broken.Feed(Encoding.ASCII.GetBytes("?\r\n"));
        Assert.Equal(RedisParseResult.ProtocolError, broken.TryParse(out _));
        Assert.False(broken.LimitExceeded);
    }

    // ---- Util

    [Fact]
    public void BinaryContentIsComparedExactly()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 0x0D, 2 });
            Assert.True(FileUtil.WriteFileIfChanged(path, new byte[] { 1, 2 }));
            File.WriteAllText(path, "a\r\nb\r\n");
            Assert.False(FileUtil.WriteFileIfChanged(path, Encoding.UTF8.GetBytes("a\nb\n")));
            Assert.True(FileUtil.WriteFileIfChanged(path, Encoding.UTF8.GetBytes("a\rb\n")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void JournalTruncatesZeroFilledTail()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var journal = new DurableOperationJournal(path)) journal.Enqueue(Guid.NewGuid(), new byte[] { 7 });
            long size = new FileInfo(path).Length;
            using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[8192]);
            using (var journal = new DurableOperationJournal(path)) Assert.Equal(1, journal.PendingCount);
            Assert.Equal(size, new FileInfo(path).Length);

            using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[] { 0, 0, 0, 0, 1 });
            Assert.Throws<InvalidDataException>(() => new DurableOperationJournal(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FullNonceCacheReportsUnavailableNotReplay()
    {
        var signer = new AuthTokenSigner(new byte[32]);
        var cache = new NonceCache(16);
        string first = signer.Issue("p", 100_000);
        Assert.Equal(TokenStatus.Ok, signer.Verify(first, 1000, out _, cache));
        for (int i = 1; i < 16; i++) Assert.Equal(TokenStatus.Ok, signer.Verify(signer.Issue("p" + i, 100_000), 1000, out _, cache));
        Assert.Equal(TokenStatus.StoreUnavailable, signer.Verify(signer.Issue("q", 100_000), 1000, out _, cache));
        Assert.Equal(TokenStatus.Replayed, signer.Verify(first, 1000, out _, cache));
    }

    // ---- Gfx

    private static string SkinnedTriangle(ushort lastIndex, int jointNode, byte vertexJoint, int uvCount)
    {
        var stream = new MemoryStream();
        var w = new BinaryWriter(stream);
        foreach (float f in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }) w.Write(f);                 // 0: POSITION/NORMAL
        for (int i = 0; i < 6; i++) w.Write(0f);                                                    // 36: UV
        for (int i = 0; i < 3; i++) { w.Write(vertexJoint); w.Write((byte)9); w.Write((byte)0); w.Write((byte)0); }  // 60: JOINTS(둘째 칸은 가중치 0)
        for (int i = 0; i < 3; i++) { w.Write(1f); w.Write(0f); w.Write(0f); w.Write(0f); }         // 72: WEIGHTS
        w.Write((ushort)0); w.Write((ushort)1); w.Write(lastIndex); w.Write((ushort)0);             // 120: indices
        foreach (float f in new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }) w.Write(f);             // 128: IBM

        string uri = "data:application/octet-stream;base64," + Convert.ToBase64String(stream.ToArray());
        static string View(int offset, int length) => $"{{\"buffer\":0,\"byteOffset\":{offset},\"byteLength\":{length}}}";
        static string Accessor(int view, int type, int count, string shape) => $"{{\"bufferView\":{view},\"componentType\":{type},\"count\":{count},\"type\":\"{shape}\"}}";
        return "{\"buffers\":[{\"uri\":\"" + uri + "\"}],\"bufferViews\":["
            + string.Join(",", View(0, 36), View(36, 24), View(60, 12), View(72, 48), View(120, 6), View(128, 64))
            + "],\"accessors\":["
            + string.Join(",", Accessor(0, 5126, 3, "VEC3"), Accessor(1, 5126, uvCount, "VEC2"), Accessor(2, 5121, 3, "VEC4"),
                Accessor(3, 5126, 3, "VEC4"), Accessor(4, 5123, 3, "SCALAR"), Accessor(5, 5126, 1, "MAT4"))
            + "],\"nodes\":[{\"mesh\":0,\"skin\":0},{}],\"skins\":[{\"joints\":[" + jointNode + "],\"inverseBindMatrices\":5}],"
            + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"NORMAL\":0,\"TEXCOORD_0\":1,\"JOINTS_0\":2,\"WEIGHTS_0\":3},\"indices\":4}]}]}";
    }

    [Fact]
    public void GltfCrossReferencesAreValidated()
    {
        GltfModel model = GltfModel.Parse(SkinnedTriangle(2, 1, 0, 3), _ => null!);
        Assert.Equal(3, model.VertexCount);
        Assert.Equal(0f, model.JointIds[1]);
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(SkinnedTriangle(999, 1, 0, 3), _ => null!));
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(SkinnedTriangle(2, 77, 0, 3), _ => null!));
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(SkinnedTriangle(2, 1, 5, 3), _ => null!));
        Assert.Throws<InvalidDataException>(() => GltfModel.Parse(SkinnedTriangle(2, 1, 0, 2), _ => null!));
    }

    // ---- Ui

    [Fact]
    public void DialogCloseButtonAndReplacementDecline()
    {
        var manager = new UiManager();
        int declined = 0;
        UiDialog dialog = UiDialog.Confirm(manager, "t", "m", "ok", () => { }, onNo: () => declined++);
        ((UiButton)dialog.Children.First(c => c.Name == "close")).Click();
        Assert.Equal(1, declined);
        Assert.Equal(0, manager.OpenCount);

        UiDialog.Confirm(manager, "a", "m", "ok", () => { }, onNo: () => declined++);
        UiDialog.Confirm(manager, "b", "m", "ok", () => { });
        Assert.Equal(2, declined);
        Assert.Equal(1, manager.OpenCount);
    }

    [Fact]
    public void OtherButtonDoesNotEndPress()
    {
        var manager = new UiManager();
        var window = new UiWindow("w", "w", 300, 200);
        int clicks = 0;
        var button = new UiButton("b", new UiRect(20, 60, 100, 30), () => clicks++);
        window.Add(button);
        manager.Show(window);
        float x = (window.Bounds.X + 30) * manager.Scale, y = (window.Bounds.Y + 70) * manager.Scale;
        manager.PointerDown(x, y, 0);
        manager.PointerDown(x, y, 1);
        manager.PointerUp(x, y, 1);
        Assert.Equal(0, clicks);
        manager.PointerUp(x, y, 0);
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void QuickMenuWithoutColumnsLaysOutInOneRow()
    {
        var manager = new UiManager();
        manager.Dock.Add("a", UiIconKind.Bag, () => { });
        manager.Dock.QuickMenu = true;
        manager.Dock.Collapsible = true;
        UiRect rect = manager.Dock.RectOf(0, 1280);
        Assert.True(rect.W > 0);
        Assert.True(manager.Dock.ExpandedQuickHeight() > 0);
    }

    [Fact]
    public void WrapKeepsSurrogatePairs()
    {
        List<string> lines = UiTextMetrics.Wrap("a😀", 10, 12);
        Assert.Equal(2, lines.Count);
        Assert.Equal("😀", lines[1]);
        Assert.Equal(10f, UiTextMetrics.Width("😀", 10));
    }
}
