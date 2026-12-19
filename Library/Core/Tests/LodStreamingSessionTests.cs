using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class LodStreamingSessionTests
{
    private sealed class Device : IChunkTextureDevice
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        private uint next;
        internal readonly HashSet<uint> Live = new();
        public void VerifyAccess() => Assert.Equal(owner, Environment.CurrentManagedThreadId);
        public uint Create(int w, int h) { VerifyAccess(); Live.Add(++next); return next; }
        public void Upload(uint texture, int w, int h, ReadOnlyMemory<byte> rgba)
        { VerifyAccess(); Assert.Contains(texture, Live); Assert.Equal(w * h * 4, rgba.Length); }
        public void Delete(uint texture) { VerifyAccess(); Assert.True(Live.Remove(texture)); }
    }
    private sealed class Source(int size, Func<ChunkKey, CancellationToken, Task>? wait = null,
        bool malformed = false) : IChunkSource
    {
        public int Width => size * 2;
        public int Height => size;
        public int ChunkSize => size;
        public int Columns => 2;
        public int Rows => 1;
        private static void Clear(ChunkBuffer b) => b.Memory.Span.Clear();
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            if (wait != null) await wait(key, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var b = ChunkBuffer.Rent(malformed ? size + 1 : size, size);
            Clear(b);
            return b;
        }
    }
    private static readonly ChunkKey A = new(0, 0), B = new(1, 0);
    private static readonly ChunkUploadBudget Budget = new(1024, 8, 1000);

    // Keep all GPU calls on the original test thread (no async continuation migration).
    private static void Eventually(Func<bool> predicate)
        => Assert.True(SpinWait.SpinUntil(predicate, TimeSpan.FromSeconds(10)), "Timed out.");

    [Fact]
    public void RealLoaderPlanStreamsCoarseThenFineAndDisposesResources()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        var device = new Device();
        using var pool = new ChunkTexturePool(device, 0, 4096);
        using var session = new LodStreamingSession(new LodChunkSource(new Source(4), new Source(2)),
            pool, 4096, 2);
        int? displayed = null;
        void Draw(LodChunkKey key, uint id) { Assert.Contains(id, device.Live); displayed = key.Level; }
        Eventually(() =>
        {
            session.RunFrame(new[] { A }, 0, Budget, Draw);
            return displayed == 1;
        });
        Eventually(() =>
        {
            session.RunFrame(new[] { A }, 0, Budget, Draw);
            return displayed == 0;
        });
        Assert.Equal(1, session.LastFrame.Drawn);
        session.StopAsync().GetAwaiter().GetResult();
        Assert.Throws<InvalidOperationException>(
            () => session.RunFrame(new[] { A }, 0, Budget, Draw));
        session.Dispose();
        Assert.Empty(device.Live);
        Assert.Equal(before.ActiveBuffers, ChunkMemoryTracker.GetSnapshot().ActiveBuffers);
    }

    [Fact]
    public void GlobalReadLimitAndSuspensionCancelAcrossLevels()
    {
        int active = 0, peak = 0, coarseB = 0, fineA = 0;
        using var gate = new ManualResetEventSlim(false);
        async Task Block(bool fine, ChunkKey key, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref active);
            int old;
            do { old = Volatile.Read(ref peak); }
            while (n > old && Interlocked.CompareExchange(ref peak, n, old) != old);
            try
            {
                if (fine && key == A)
                {
                    Interlocked.Increment(ref fineA);
                    gate.Set();
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
                if (!fine && key == B)
                {
                    Interlocked.Increment(ref coarseB);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
            }
            finally { Interlocked.Decrement(ref active); }
        }

        var device = new Device();
        using var pool = new ChunkTexturePool(device, 0, 4096);
        using var session = new LodStreamingSession(new LodChunkSource(
            new Source(4, (k, ct) => Block(true, k, ct)),
            new Source(2, (k, ct) => Block(false, k, ct))), pool, 4096, 1);
        Eventually(() =>
        {
            session.RunFrame(new[] { A }, 0, Budget, (_, _) => {});
            return gate.IsSet;
        });
        session.RunFrame(new[] { A, B }, 0, Budget, (_, _) => {});
        // B's loader can dispatch, but its source read cannot begin while fine A owns the only slot.
        Eventually(() => session.GetStreamingDiagnostics(1).Active == 1);
        Assert.Equal(1, Volatile.Read(ref fineA));
        Assert.Equal(0, Volatile.Read(ref coarseB));
        session.Suspend();
        session.StopAsync().GetAwaiter().GetResult();
        Assert.Equal(0, Volatile.Read(ref active));
        Assert.Equal(1, Volatile.Read(ref peak));
    }

    [Fact]
    public void MalformedSourceIsRejectedBeforeGpuUpload()
    {
        var device = new Device();
        using var pool = new ChunkTexturePool(device, 0, 4096);
        using var session = new LodStreamingSession(new LodChunkSource(new Source(4, malformed: true)),
            pool, 4096);
        Eventually(() =>
        {
            session.RunFrame(new[] { A }, 0, Budget, (_, _) => Assert.Fail("Unexpected draw"));
            return session.GetRetryDiagnostics(0).Exhausted == 1;
        });
        Assert.Empty(device.Live);
        Assert.Equal(0, session.LastFrame.Drawn);
    }

    [Fact]
    public void RejectsImpossibleCpuBudgetBeforeStartingWorkers()
    {
        var device = new Device();
        using var pool = new ChunkTexturePool(device);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LodStreamingSession(
            new LodChunkSource(new Source(4), new Source(2)), pool, 32));
    }
}
