using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class GS02AConnectionAdmissionTests
{
    private sealed class TestSession : Session
    {
        protected override int OnRecv(ReadOnlySpan<byte> buffer) => buffer.Length;
    }

    private static IPEndPoint Endpoint => new(IPAddress.Loopback, 0);

    private static async Task Eventually(Func<bool> condition)
    {
        long deadline = Environment.TickCount64 + 10000;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
        Assert.True(condition(), "Expected socket state was not reached.");
    }

    private static async Task<TcpClient> Connect(ServerService server)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            var endpoint = server.LocalEndPoint!;
            await client.ConnectAsync(endpoint.Address, endpoint.Port).WaitAsync(TimeSpan.FromSeconds(5));
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    [Fact]
    public void AtomicReservationsNormalizeMappedIpAndReleaseKeys()
    {
        var limiter = new PeerConnectionLimiter(4);
        var leases = new ConcurrentBag<PeerConnectionLimiter.Lease>();
        Parallel.For(0, 200, i =>
        {
            var address = i % 2 == 0 ? IPAddress.Loopback : IPAddress.Loopback.MapToIPv6();
            var lease = limiter.TryAcquire(address);
            if (lease != null) leases.Add(lease);
        });

        Assert.Equal(4, leases.Count);
        Assert.Equal((1, 4), limiter.Snapshot());
        using (var different = limiter.TryAcquire(IPAddress.Parse("192.0.2.1")))
        {
            Assert.NotNull(different);
            Assert.Equal((2, 5), limiter.Snapshot());
        }

        foreach (var lease in leases)
        {
            lease.Dispose();
            lease.Dispose();
        }
        Assert.Equal((0, 0), limiter.Snapshot());
        Assert.Null(limiter.TryAcquire(null));
        Assert.Equal((0, 0), limiter.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerLimitRejectsBeforeFactoryAndReopensAfterDisconnect(bool startOnThreadPool)
    {
        int factories = 0;
        using var server = new ServerService(Endpoint, () =>
        {
            Interlocked.Increment(ref factories);
            return new TestSession();
        }, new NetServiceOptions { MaxSessionCount = 8, MaxSessionsPerIp = 1, StartOnThreadPool = startOnThreadPool });
        Assert.True(server.Start());

        using var first = await Connect(server);
        await Eventually(() => server.GetStats().TotalConnected == 1);
        using var rejected = await Connect(server);
        await Eventually(() => server.GetPeerAdmissionStats().Rejected == 1);
        Assert.Equal(1, Volatile.Read(ref factories));
        Assert.Equal(1L, server.GetStats().TotalRejected);
        Assert.Equal(1, server.GetPeerAdmissionStats().ReservedSlots);

        first.Dispose();
        await Eventually(() => server.Sessions.Count == 0 && server.GetPeerAdmissionStats().ReservedSlots == 0);
        using var replacement = await Connect(server);
        await Eventually(() => server.GetStats().TotalConnected == 2);
        Assert.Equal(2, Volatile.Read(ref factories));

        Assert.True(await server.CloseAsync(10000));
        Assert.Equal(new PeerAdmissionSnapshot(1, 0, 0, 1), server.GetPeerAdmissionStats());
    }

    [Fact]
    public async Task FactoryFailureDoesNotLeakGlobalOrPeerReservation()
    {
        int calls = 0;
        using var server = new ServerService(Endpoint, () =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("injected factory failure");
            return new TestSession();
        }, new NetServiceOptions { MaxSessionCount = 1, MaxSessionsPerIp = 1 });
        Assert.True(server.Start());

        using var failed = await Connect(server);
        // Peer release precedes global slot release. Wait for EOF/reset before attempting another connection.
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try { Assert.Equal(0, await failed.GetStream().ReadAsync(new byte[1].AsMemory(), cts.Token)); }
            catch (IOException) { } // TCP reset is also a closed socket.
        }
        await Eventually(() => Volatile.Read(ref calls) == 1 && server.GetPeerAdmissionStats().ReservedSlots == 0);
        using var recovered = await Connect(server);
        await Eventually(() => server.GetStats().TotalConnected == 1);
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.True(server.Close(10000));
        Assert.Equal(0, server.GetPeerAdmissionStats().ActivePeers);
    }

    [Fact]
    public async Task DisabledPeerLimitPreservesGlobalLimit()
    {
        using var server = new ServerService(Endpoint, () => new TestSession(),
            new NetServiceOptions { MaxSessionCount = 2 });
        Assert.True(server.Start());
        using var first = await Connect(server);
        using var second = await Connect(server);
        await Eventually(() => server.GetStats().TotalConnected == 2);
        using var third = await Connect(server);
        await Eventually(() => server.GetStats().TotalRejected == 1);
        Assert.Equal(default(PeerAdmissionSnapshot), server.GetPeerAdmissionStats());
        Assert.True(server.Close(10000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutCloseDoesNotPublishBlockedFactoryOrDisposeActiveAcceptSlot(bool asynchronous)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var server = new ServerService(Endpoint, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("test gate");
            return new TestSession();
        }, new NetServiceOptions { MaxSessionCount = 4, MaxSessionsPerIp = 1, AcceptCount = 1 });
        Assert.True(server.Start());

        using var client = await Connect(server);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, server.GetPeerAdmissionStats().ReservedSlots);
            bool closed = asynchronous ? await server.CloseAsync(30) : server.Close(30);
            Assert.False(closed);
            Assert.Equal(0, server.Sessions.Count);
            Assert.False(server.Close(0)); // Still an owned accept slot.
        }
        finally { release.Set(); }

        Assert.True(await server.CloseAsync(10000));
        Assert.Equal(0, server.Sessions.Count);
        Assert.Equal(0L, server.GetStats().TotalConnected);
        Assert.Equal(new PeerAdmissionSnapshot(1, 0, 0, 0), server.GetPeerAdmissionStats());
    }

    [Fact]
    public async Task CancellationOnlyCancelsCloseWait()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var server = new ServerService(Endpoint, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("test gate");
            return new TestSession();
        }, new NetServiceOptions { MaxSessionsPerIp = 1, AcceptCount = 1 });
        Assert.True(server.Start());
        using var client = await Connect(server);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.CloseAsync(10000, canceled.Token));
            Assert.True(server.IsClosing);
        }
        finally { release.Set(); }
        Assert.True(server.Close(10000));
        Assert.Equal(0, server.GetPeerAdmissionStats().ReservedSlots);
    }
}
