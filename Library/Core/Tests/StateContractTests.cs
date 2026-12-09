using System.Net;
using System.Net.Sockets;
using Core.Data;
using Core.Net;
using Core.Util;
using Xunit;

namespace Core.Tests;

/// <summary>상태 전이의 계약: 종료 사유, 취소, 중첩 전이, 키별 손실 판정, SQL 분할.</summary>
public class StateContractTests
{
    private sealed class ReasonSession : Session
    {
        public readonly TaskCompletionSource<CloseReason> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length;
        protected override void OnDisconnected(CloseReason reason) => Closed.TrySetResult(reason);
    }

    [Fact]
    public async Task FirstDisconnectAfterSendReasonIsKept()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new ClientService((IPEndPoint)listener.LocalEndPoint!, () => new ReasonSession(),
            new NetServiceOptions { MaxSendQueueBytes = 64 * 1024 * 1024 });
        Task<Session> connecting = client.ConnectAsync();
        using Socket peer = await listener.AcceptAsync();
        var session = (ReasonSession)await connecting;

        // 상대가 읽지 않는 동안에는 송신이 남아 있어 종료가 예약 상태로 머문다.
        for (int i = 0; i < 256; i++) session.Send(new byte[60_000]);
        session.DisconnectAfterSend(CloseReason.IdleTimeout);
        session.DisconnectAfterSend(CloseReason.ProtocolError);

        var buffer = new byte[65536];
        _ = Task.Run(async () =>
        {
            try { while (await peer.ReceiveAsync(buffer, SocketFlags.None) > 0) { } peer.Shutdown(SocketShutdown.Both); }
            catch (Exception) { }
        });
        Assert.True(await Task.WhenAny(session.Closed.Task, Task.Delay(10_000)) == session.Closed.Task);
        Assert.Equal(CloseReason.IdleTimeout, await session.Closed.Task);
    }

    private sealed class TlsSink : TlsSession { protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length; }

    [Fact]
    public void TlsListenFailureReportsActualSocketError()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        // 203.0.113.0/24 는 문서용 주소라 로컬 인터페이스에 없다.
        using var server = new TlsServerService(new IPEndPoint(IPAddress.Parse("203.0.113.1"), 0), () => new TlsSink(), new TlsServiceOptions { ServerCertificate = cert });
        SocketException error = Assert.Throws<SocketException>(() => server.Start());
        Assert.Equal(SocketError.AddressNotAvailable, error.SocketErrorCode);
    }

    [Fact]
    public async Task RequestCancelledDuringRegistrationIsNotSent()
    {
        using var cts = new CancellationTokenSource();
        bool cancelOnClock = false;
        using var requests = new PendingRequests<int>(clock: () => { if (cancelOnClock) cts.Cancel(); return 0; });
        cancelOnClock = true;
        bool sent = false;
        Task<int> task = requests.RequestAsync(1, 1000, _ => sent = true, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(sent);
        Assert.Equal(0, requests.Count);
    }

    [Fact]
    public void DefaultReceiveBufferIsKeptAndHoldsLargestPacket()
    {
        int capacity = RecvBuffer.ComputeCapacity(NetConstants.BufferSizeDefault);
        Assert.True(capacity >= PacketHeader.MaxPacketSize);
        Assert.True(capacity <= NetConstants.RecvKeepCapacity);
    }

    [Fact]
    public void HugeTtlDoesNotOverflow()
    {
        var cache = new TtlCache<int, int>(1000);
        cache.Set(1, 2, nowMs: 5000, ttlMs: long.MaxValue);
        Assert.True(cache.TryGet(1, 6000, out int value));
        Assert.Equal(2, value);
    }

    [Fact]
    public void ThrowingShutdownCallbackStillSignalsRequest()
    {
        using var shutdown = new ShutdownCoordinator();
        shutdown.Token.Register(() => throw new InvalidOperationException("callback"));
        shutdown.RequestShutdown();
        Assert.True(shutdown.WhenRequested.IsCompleted);
    }

    [Fact]
    public async Task TimedOutHookKeepsUsableToken()
    {
        using var shutdown = new ShutdownCoordinator();
        var observed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        shutdown.Register("slow", async token =>
        {
            await Task.Delay(300);
            try { _ = token.WaitHandle; observed.TrySetResult(null); }
            catch (Exception e) { observed.TrySetResult(e); }
        }, timeoutMs: 50);
        IReadOnlyList<HookResult> results = await shutdown.RunAsync();
        Assert.Equal(HookOutcome.TimedOut, results[0].Outcome);
        Assert.Null(await observed.Task);
    }

    private enum Phase { Idle, Chase, Attack, Dead }

    [Fact]
    public void NestedTransitionIsJudgedFromDestination()
    {
        var machine = new StateMachine<Phase>(Phase.Idle)
            .Allow(Phase.Idle, Phase.Chase, Phase.Dead)
            .Allow(Phase.Chase, Phase.Attack);
        bool dead = true, attack = false;
        machine.OnExit(Phase.Idle, _ =>
        {
            dead = machine.TryChange(Phase.Dead);          // Chase 에서는 갈 수 없다
            attack = machine.TryChange(Phase.Attack);      // Chase 에서는 갈 수 있다
        });
        Assert.True(machine.TryChange(Phase.Chase));
        Assert.False(dead);
        Assert.True(attack);
        Assert.Equal(Phase.Attack, machine.Current);
    }

    [Fact]
    public void FlushKeyIgnoresLossOfOtherKeys()
    {
        using var worker = new WriteBehindWorker<int, int>("loss",
            (batch, _) => { if (batch.Any(x => x.Key == 1)) throw new InvalidOperationException("poison"); },
            (key, _, _) => { if (key == 1) throw new InvalidOperationException("poison"); },
            flushIntervalMs: 10, maxAttempts: 1, retryBackoffMs: 1);
        worker.Enqueue(1, 1);
        Assert.False(worker.FlushKeyWithoutLoss(1, 5000));
        worker.Enqueue(2, 2);
        Assert.True(worker.FlushKeyWithoutLoss(2, 5000));
        Assert.False(worker.FlushKeyWithoutLoss(1, 0));
        Assert.True(worker.HasDataLoss);
    }

    [Fact]
    public void UpsertUsesRowAlias()
    {
        string sql = SqlBuilder.UpsertRows("t", new[] { "id", "v" }, new[] { "id" }, 1);
        Assert.True(sql.Contains("AS new_row ON DUPLICATE KEY UPDATE") && sql.Contains("= new_row."));
        Assert.False(SqlBuilder.UpsertRows("t", new[] { "id" }, new[] { "id" }, 1).Contains("new_row"));
    }

    [Fact]
    public void LargeRowsAreSplitByEncodedSize()
    {
        string korean = new string('가', 100_000);          // UTF-8 약 300KB
        var rows = new List<object?[]>();
        for (int i = 0; i < 4; i++) rows.Add(new object?[] { i, korean });
        List<SqlBatch.Command> commands = new SqlBatch().AddInsertRows("t", new[] { "id", "v" }, rows).BuildCommands();
        Assert.Equal(4, commands.Count);
        Assert.Equal(8, commands.Sum(c => c.ParameterCount));
    }
}
