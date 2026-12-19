using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

public sealed class LodPromotionPlannerTests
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
    private static LodPromotionPlanner Planner() => new(new LodChunkSource(
        new Source(4), new Source(2), new Source(1)));
    private static readonly ChunkKey A = new(0,0), B = new(1,0);

    [Fact]
    public void CoveragePrecedesRefinementAndDuplicatesAreRemoved()
    {
        var p = Planner();
        var ready = new HashSet<LodChunkKey> { new(A,2) };
        var f = p.Plan(new[] { A,B,A },0,ready.Contains);
        Assert.Equal(2,f.Presentations.Count);
        Assert.Equal(new LodChunkKey(B,2),f.Requests[0]);
        Assert.Equal(new LodChunkKey(A,1),f.Requests[1]);
        Assert.Null(f.Presentations[1].DisplayLevel);
    }

    [Fact]
    public void PromotionsAreBoundedAndRetainFallback()
    {
        var p = Planner();
        var ready = new HashSet<LodChunkKey> { new(A,2),new(B,2) };
        p.Plan(new[] { A,B },0,ready.Contains);
        ready.Add(new(A,1)); ready.Add(new(B,1)); ready.Add(new(A,0));
        var f = p.Plan(new[] { A,B },0,ready.Contains,1);
        Assert.Equal(1,f.Promotions);
        Assert.Equal((int?)1,f.Presentations[0].DisplayLevel);
        Assert.Equal((int?)2,f.Presentations[1].DisplayLevel);
        f = p.Plan(new[] { A,B },0,ready.Contains,0);
        Assert.Equal(0,f.Promotions);
        Assert.Equal((int?)1,f.Presentations[0].DisplayLevel);
        f = p.Plan(new[] { A,B },0,ready.Contains,2);
        Assert.Equal(2,f.Promotions);
        Assert.Equal((int?)0,f.Presentations[0].DisplayLevel);
        Assert.Equal((int?)1,f.Presentations[1].DisplayLevel);
    }

    [Fact]
    public void EvictionZoomOutAndResetDoNotReturnStaleResidents()
    {
        var p = Planner();
        var ready = new HashSet<LodChunkKey> { new(A,0) };
        p.Plan(new[] { A },0,ready.Contains);
        var f = p.Plan(new[] { A },2,ready.Contains);
        Assert.Equal((int?)0,f.Presentations[0].DisplayLevel);
        Assert.Equal(new LodChunkKey(A,2),Assert.Single(f.Requests));
        ready.Clear(); ready.Add(new(A,2));
        f = p.Plan(new[] { A },0,ready.Contains);
        Assert.Equal((int?)2,f.Presentations[0].DisplayLevel);
        ready.Clear();
        Assert.Null(p.Plan(new[] { A },0,ready.Contains).Presentations[0].DisplayLevel);
        p.Reset();
        ready.Add(new(A,0));
        Assert.Equal((int?)0,p.Plan(new[] { A },0,ready.Contains,0).Presentations[0].DisplayLevel);
    }
}
