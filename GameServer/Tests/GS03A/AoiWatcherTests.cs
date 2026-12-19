using Game.ZoneCore;
using Xunit;

public sealed class AoiWatcherTests
{
    private sealed class Probe(ulong id, bool watcher) : ZoneEntity(id, watcher ? EntityType.Player : EntityType.Monster)
    {
        public readonly HashSet<ulong> Seen = new();
        protected override bool IsAoiWatcher() => watcher;
        protected override void OnAoiEnter(ZoneEntity other) => Assert.True(Seen.Add(other.Id));
        protected override void OnAoiLeave(ZoneEntity other) => Assert.True(Seen.Remove(other.Id));
    }

    [Fact]
    public void FirstAndLastWatcherPreserveNotificationsAndQueries()
    {
        var grid = new GridAOI<Probe>();
        Assert.True(grid.Init(0, 0, 128, 128, 16, 1, 0));
        var a = new Probe(1, false);
        var b = new Probe(2, false);
        var w = new Probe(3, true);
        a.SetStartPos(new Vec2(2, 2));
        b.SetStartPos(new Vec2(3, 3));
        w.SetStartPos(new Vec2(4, 4));
        Assert.True(grid.Add(a));
        Assert.True(grid.Add(b));
        Assert.Equal(0, grid.WatcherCount);
        Assert.Empty(a.Seen);
        grid.ForEachWatcherInRadius(a.Pos, 100, _ => Assert.True(false));
        grid.ForEachWatcherNeighbor(a, _ => Assert.True(false));
        Assert.True(grid.Add(w));
        Assert.Equal(1, grid.WatcherCount);
        Assert.True(w.Seen.SetEquals(new ulong[] { 1, 2 }));
        Assert.Contains(3UL, a.Seen);
        var hits = new List<ulong>();
        grid.ForEachWatcherInRadius(a.Pos, 10, p => hits.Add(p.Id));
        Assert.Equal(new ulong[] { 3 }, hits);
        a.SetStartPos(new Vec2(100, 100));
        Assert.True(grid.Update(a));
        Assert.Empty(a.Seen);
        Assert.DoesNotContain(1UL, w.Seen);
        grid.Remove(w);
        Assert.Equal(0, grid.WatcherCount);
        Assert.Empty(b.Seen);
        Assert.Empty(w.Seen);
        grid.Remove(a);
        grid.Remove(b);
        Assert.Equal(0, grid.EntityCount);
        Assert.True(grid.Init(0, 0, 128, 128, 16));
        Assert.Equal(0, grid.WatcherCount);
    }
}
