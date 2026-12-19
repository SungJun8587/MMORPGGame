using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

public sealed class LodSelectorTests
{
    private sealed class Source(int size) : IChunkSource
    {
        public int Width => size;
        public int Height => size;
        public int ChunkSize => size;
        public int Columns => 1;
        public int Rows => 1;
        public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private static LodChunkSource Catalog() => new(
        new Source(1024), new Source(512), new Source(256), new Source(128));

    [Fact]
    public void InitialSelectionAndLargeZoomChanges()
    {
        var s = new LodSelector(Catalog());
        Assert.Equal(1, s.Select(0.5));
        Assert.Equal(3, s.Select(0.01));
        Assert.Equal(0, s.Select(2));
        s.Reset();
        Assert.Null(s.CurrentLevel);
        Assert.Equal(2, s.Select(0.25));
    }

    [Fact]
    public void HysteresisPreventsOscillation()
    {
        var s = new LodSelector(Catalog());
        Assert.Equal(0, s.Select(0.6));
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(0, s.Select(0.49));
            Assert.Equal(0, s.Select(0.51));
        }
        Assert.Equal(1, s.Select(0.42));
        Assert.Equal(1, s.Select(0.57));
        Assert.Equal(0, s.Select(0.58));
    }

    [Fact]
    public void ProjectedSizeUsesDemandingAxisAndClamps()
    {
        var s = new LodSelector(Catalog(), 1, 2);
        Assert.Equal(1, s.SelectProjected(512, 128, new(0,0,1024,1024)));
        Assert.Equal(2, s.Select(0.001));
        Assert.Equal(1, s.Select(100));
    }

    [Fact]
    public void InvalidInputDoesNotChangeState()
    {
        var s = new LodSelector(Catalog());
        s.Select(1);
        foreach (double v in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => s.Select(v));
        Assert.Equal((int?)0, s.CurrentLevel);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LodSelector(Catalog(), 2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LodSelector(Catalog(), hysteresis: 0.5));
    }
}
