using System.Diagnostics;
using System.Net;
using Core.Net;
using static Game.Server.Stress.Program;

namespace Game.Server.Stress;

internal static class NetworkWorkload
{
    private sealed class Counter { public long Bytes; }

    private sealed class Sink(Counter counter) : Session
    {
        protected override int OnRecv(ReadOnlySpan<byte> buffer)
        {
            Interlocked.Add(ref counter.Bytes, buffer.Length);
            return buffer.Length;
        }
    }

    public static async Task<WorkResult> RunAsync(int sessions, CancellationToken ct)
    {
        const int packets = 16, bytes = 4096;
        var watch = Stopwatch.StartNew();
        var counter = new Counter();
        var opt = new NetServiceOptions { ZeroByteRecv = true, MaxSendQueueBytes = 1024 * 1024 };
        using var server = new ServerService(new IPEndPoint(IPAddress.Loopback, 0), () => new Sink(counter), opt);
        Check(server.Start(), "Loopback server failed to start.");
        using var client = new ClientService(server.LocalEndPoint!, () => new Sink(new Counter()), opt);
        var peers = new List<Session>();
        try
        {
            // Connect repeatedly, but keep only our own loopback sessions.
            for (int i = 0; i < sessions; ++i)
                peers.Add(await client.ConnectAsync(ct).WaitAsync(StepTimeout, ct));

            byte[] data = new byte[bytes];
            var send = SendBufferManager.Create(data);
            await Task.WhenAll(peers.Select(peer => Task.Run(() =>
            {
                for (int j = 0; j < packets; ++j)
                {
                    ct.ThrowIfCancellationRequested();
                    Check(peer.Send(send), "Unexpected loopback send rejection.");
                }
            }, ct)));
            long expected = (long)sessions * packets * bytes;
            await WaitUntilAsync(() => Interlocked.Read(ref counter.Bytes) >= expected, ct, "Loopback data not drained.");
            Check(Interlocked.Read(ref counter.Bytes) == expected, "Loopback byte mismatch.");
            // Deterministic overflow: a single packet larger than the configured queue cap.
            Check(!peers[0].Send(SendBufferManager.Open(1024 * 1024 + 1).Close(1024 * 1024 + 1)),
                "Oversized packet accepted.");
            Check(!peers[0].IsConnected, "Overflow did not disconnect the affected session.");
            foreach (Session peer in peers) peer.Disconnect();
            await WaitUntilAsync(() => peers.All(p => !p.IsConnected && p.PendingSendBytes == 0),
                ct, "Client disconnect retained send bytes.");
            Check(await client.CloseAsync(5000, ct), "Client service close failed.");
            Check(await server.CloseAsync(5000, ct), "Server service close failed.");
            Check(client.Sessions.Count == 0 && server.Sessions.Count == 0, "Session table retained closed sessions.");
            return new("network", (long)sessions * packets, watch.Elapsed.TotalMilliseconds,
                new() { ["sessions"] = sessions, ["receivedBytes"] = expected, ["overflowRejected"] = 1,
                    ["pendingSendBytes"] = peers.Sum(p => p.PendingSendBytes) });
        }
        finally { foreach (Session peer in peers) peer.Disconnect(); }
    }
}
