using Core.Net;
using Xunit;

namespace Core.Tests;

public sealed class SessionTableTests
{
    private sealed class Peer(long id) : INetSession
    {
        public long SessionId => id;
        public bool IsConnected => true;
        public long BytesReceived => 0;
        public long BytesSent => 0;
        public long PendingSendBytes => 0;
        public int Starts;
        public void Disconnect(CloseReason reason) { }
        public void CheckIdle(long nowTick, int timeoutMs) { }
        public bool EnqueueSend(SendBuffer buffer, out bool needStart)
        {
            needStart = true;
            return true;
        }
        public void StartSend() => Interlocked.Increment(ref Starts);
    }

    [Fact]
    public void StaleSessionCannotRemoveReplacement()
    {
        var table = new SessionTable<Peer>();
        var old = new Peer(1);
        var current = new Peer(1);
        Assert.True(table.Add(old));
        Assert.True(table.Remove(old));
        Assert.True(table.Add(current));
        Assert.False(table.Remove(old));
        Assert.True(table.TryGet(1, out var found));
        Assert.Same(current, found);
        Assert.True(table.Remove(current));
        Assert.True(table.IsEmpty);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(129)]
    public void BroadcastStartsEveryAcceptedSession(int count)
    {
        var table = new SessionTable<Peer>();
        var peers = Enumerable.Range(1, count).Select(id => new Peer(id)).ToArray();
        foreach (var peer in peers) Assert.True(table.Add(peer));
        table.Broadcast(SendBufferManager.Create(new byte[1]));
        Assert.True(SpinWait.SpinUntil(() => peers.All(p => Volatile.Read(ref p.Starts) == 1), 5000));
    }
}
