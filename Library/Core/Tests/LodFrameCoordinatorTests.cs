using Core.Graphics.Chunked;
using Core.Gfx.ChunkTextures;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class LodFrameCoordinatorTests
{
    private sealed class Source(int size) : IChunkSource
    {
        public int Width => size * 2;
        public int Height => size;
        public int ChunkSize => size;
        public int Columns => 2;
        public int Rows => 1;
        public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
            => throw new NotSupportedException();
    }
    private sealed class Device : IChunkTextureDevice
    {
        private uint _next;
        public readonly HashSet<uint> Live = new();
        public void VerifyAccess() {}
        public uint Create(int width, int height) { uint id = ++_next; Live.Add(id); return id; }
        public void Upload(uint texture, int width, int height, ReadOnlyMemory<byte> rgba)
            => Assert.Contains(texture, Live);
        public void Delete(uint texture) => Assert.True(Live.Remove(texture));
    }

    [Fact]
    public void RepeatedZoomAndInsufficientBudgetKeepCoverage()
    {
        var device = new Device();
        using var pool = new ChunkTexturePool(device, 0, 64);
        using var c = new LodFrameCoordinator(new LodChunkSource(new Source(4), new Source(2)), pool, 4096);
        var a = new ChunkKey(0,0);
        Assert.True(c.GetCpuCache(1).TryAddOwned(a, ChunkBuffer.Rent(2,2)));
        Assert.True(c.GetCpuCache(0).TryAddOwned(a, ChunkBuffer.Rent(4,4)));
        var budget = new ChunkUploadBudget(64, 1, 10000);
        void Draw(LodChunkKey k, uint id) => Assert.Contains(id, device.Live);
        c.RunFrame(new[] { a }, 0, budget, Draw);
        Assert.Equal(0, c.LastFrame.Drawn);
        for (int i = 0; i < 100; i++)
        {
            c.RunFrame(new[] { a }, i % 2, budget, Draw);
            Assert.Equal(1, c.LastFrame.Drawn);
            Assert.Equal(1.0, c.LastFrame.Coverage);
            Assert.Equal(1, c.LastFrame.DisplayDistribution[1]);
            Assert.InRange(c.LastFrame.ReservedBytes, 0L, 64L);
            Assert.InRange(c.GetMemoryDiagnostics().Pool.TotalBytes, 0L, 64L);
        }
        Assert.Equal(101L, c.LastFrame.Frame);
        Assert.Equal(100L, c.LastFrame.TotalDrawn);
        c.Dispose();
        Assert.Empty(device.Live);
    }

    [Fact]
    public void SharedBudgetPreservesCoverageAndReclaimsOtherLevel()
    {
        var device = new Device();
        using var pool = new ChunkTexturePool(device, 0, 80);
        using var c = new LodFrameCoordinator(new LodChunkSource(new Source(4), new Source(2)), pool, 4096);
        var a = new ChunkKey(0,0);
        var b = new ChunkKey(1,0);
        Assert.Equal(4096L, c.GetCpuCache(0).BudgetBytes + c.GetCpuCache(1).BudgetBytes);
        Assert.True(c.GetCpuCache(1).TryAddOwned(a, ChunkBuffer.Rent(2,2)));
        Assert.True(c.GetCpuCache(1).TryAddOwned(b, ChunkBuffer.Rent(2,2)));
        Assert.True(c.GetCpuCache(0).TryAddOwned(a, ChunkBuffer.Rent(4,4)));
        var budget = new ChunkUploadBudget(64, 1, 10000);
        var drawn = new List<LodChunkKey>();
        void Draw(LodChunkKey k, uint id) { Assert.Contains(id, device.Live); drawn.Add(k); }
        c.RunFrame(new[] { b }, 1, budget, Draw);
        c.RunFrame(new[] { a }, 0, budget, Draw);
        Assert.Empty(drawn);
        c.RunFrame(new[] { a }, 0, budget, Draw);
        Assert.Equal(new LodChunkKey(a,1), Assert.Single(drawn));
        Assert.Equal(80L, pool.GetMemorySnapshot().ActiveBytes);
        drawn.Clear();
        c.RunFrame(new[] { a }, 0, budget, Draw);
        Assert.Equal(new LodChunkKey(a,0), Assert.Single(drawn));
        Assert.Equal(1, c.LastFrame.ReachedTarget);
        Assert.Equal(2L, c.LastFrame.TargetDelayFramesSum);
        Assert.Equal(1, c.LastFrame.PlannedPromotions);
        Assert.Equal(1, c.LastFrame.DisplayDistribution[0]);
        c.Dispose();
        Assert.Empty(device.Live);
    }
}
