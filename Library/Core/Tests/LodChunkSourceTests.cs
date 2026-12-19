using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[Collection("Chunked memory isolation")]
public sealed class LodChunkSourceTests
{
    private sealed class Source(int width, int height, int size) : IChunkSource
    {
        public int Width => width;
        public int Height => height;
        public int ChunkSize => size;
        public int Columns => 1 + (width - 1) / size;
        public int Rows => 1 + (height - 1) / size;
        public bool WrongSize;
        public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var b = ChunkBuffer.Rent(WrongSize ? 1 : Math.Min(size, width - key.X * size),
                Math.Min(size, height - key.Y * size));
            b.Memory.Span.Fill((byte)size);
            return ValueTask.FromResult(b);
        }
    }

    [Fact]
    public async Task AlignedOddEdgesAndIndependentLevels()
    {
        var lod = new LodChunkSource(new Source(2051,1027,1024),
            new Source(1026,514,512), new Source(513,257,256));
        Assert.Equal(3, lod.Columns);
        Assert.Equal(2, lod.Rows);
        var key = new ChunkKey(2,1);
        Assert.Equal(new LodChunkBounds(2048,1024,3,3), lod.GetWorldBounds(key));
        for (int level = 0; level < 3; level++)
        {
            var k = new LodChunkKey(key,level);
            int expected = level == 0 ? 3 : level == 1 ? 2 : 1;
            var bounds = lod.GetPixelBounds(k);
            Assert.Equal(expected,bounds.Width);
            Assert.Equal(expected,bounds.Height);
            var b = await lod.ReadChunkAsync(k);
            try { Assert.Equal(expected,b.Width); Assert.Equal(expected,b.Height); }
            finally { b.Release(); }
        }
        Assert.NotEqual(new LodChunkKey(key,0),new LodChunkKey(key,1));
    }

    [Fact]
    public void RejectsMisalignedSourcesAndInvalidKeys()
    {
        Assert.Throws<ArgumentException>(() => new LodChunkSource(
            new Source(2051,1027,1024),new Source(1025,514,512)));
        var lod = new LodChunkSource(new Source(8,8,4));
        Assert.Throws<ArgumentOutOfRangeException>(() => lod.GetSource(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => lod.GetWorldBounds(new ChunkKey(-1,0)));
    }

    [Fact]
    public async Task InvalidBufferIsReleasedAndCancellationIsHonored()
    {
        var source = new Source(8,8,4) { WrongSize = true };
        var lod = new LodChunkSource(source);
        var key = new LodChunkKey(new ChunkKey(0,0),0);
        var before = ChunkMemoryTracker.GetSnapshot();
        await Assert.ThrowsAsync<InvalidDataException>(async () => { await lod.ReadChunkAsync(key); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        { await lod.ReadChunkAsync(key,new CancellationToken(true)); });
        Assert.Equal(before.ActiveBuffers,ChunkMemoryTracker.GetSnapshot().ActiveBuffers);
        Assert.Equal(before.ActiveReferences,ChunkMemoryTracker.GetSnapshot().ActiveReferences);
    }
}
