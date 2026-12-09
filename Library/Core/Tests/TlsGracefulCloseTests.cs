using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class TlsGracefulCloseTests
{
    private const int Chunk = 8000;
    private const int Chunks = 400;

    private sealed class SenderSession : TlsSession
    {
        public readonly TaskCompletionSource<CloseReason> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 대량 전송을 걸어 두고 바로 종료를 예약한다. 상대의 데이터도 계속 들어오는 중이다.
        protected override int OnRecv(ReadOnlySpan<byte> buffer)
        {
            var chunk = new byte[Chunk];
            Array.Fill(chunk, (byte)7);
            for (int i = 0; i < Chunks; ++i)
                Send(chunk);
            DisconnectAfterSend(CloseReason.IdleTimeout);
            return buffer.Length;
        }

        protected override void OnDisconnected(CloseReason reason) => Closed.TrySetResult(reason);
    }

    private sealed class ReceiverSession : TlsSession
    {
        public long Received;
        public long Corrupted;
        public readonly TaskCompletionSource<CloseReason> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override int OnRecv(ReadOnlySpan<byte> buffer)
        {
            foreach (byte b in buffer)
                if (b != 7) ++Corrupted;
            Received += buffer.Length;
            Send(new byte[100]);        // 종료를 기다리는 쪽으로도 데이터가 흐른다
            return buffer.Length;
        }

        protected override void OnDisconnected(CloseReason reason) => Closed.TrySetResult(reason);
    }

    private static X509Certificate2 MakeCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 temporary = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        return new X509Certificate2(temporary.Export(X509ContentType.Pfx));
    }

    [Fact]
    public async Task DisconnectAfterSendDeliversEverythingAndClosesBothSides()
    {
        using X509Certificate2 certificate = MakeCertificate();
        for (int round = 0; round < 20; ++round)
        {
            var sender = new SenderSession();
            var receiver = new ReceiverSession();
            using var server = new TlsServerService(new IPEndPoint(IPAddress.Loopback, 0), () => sender,
                new TlsServiceOptions { ServerCertificate = certificate, GracefulCloseTimeoutMs = 10000 });
            server.Start();
            using var client = new TlsClientService(server.LocalEndPoint!, () => receiver,
                new TlsServiceOptions { TargetHost = "localhost", RemoteCertificateValidation = (_, _, _, _) => true });
            await client.ConnectAsync();
            Assert.True(receiver.Send(new byte[1]));

            Assert.Equal(CloseReason.RemoteClosed, await receiver.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            // 상대의 종료를 확인하고 닫는다: 강제 종료 시한(10초)보다 훨씬 먼저 끝난다
            Assert.Equal(CloseReason.IdleTimeout, await sender.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal((long)Chunk * Chunks, receiver.Received);
            Assert.Equal(0L, receiver.Corrupted);
        }
    }
}
