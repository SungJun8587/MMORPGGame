using System.Collections.Generic;
using Game.ZoneCore;
using Xunit;

public class BlockMapPathTests
{
    private static Vec2 Point(float x, float y) => new Vec2 { X = x, Y = y };

    [Theory]
    [InlineData(32)]
    [InlineData(4096)]
    public void DetourAndRepeatedSearchPreserveClearSegments(int width)
    {
        var map = new BlockMap();
        Assert.True(map.Init(0, 0, width, width, 1));
        map.AddRect(5, 0, 1, 10);
        var from = Point(2.5f, 2.5f);
        var to = Point(8.5f, 2.5f);
        var path = new List<Vec2>();
        Assert.False(map.IsSegmentClear(from, to));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(map.FindPath(from, to, path));
            var previous = from;
            foreach (var point in path)
            {
                Assert.True(map.IsSegmentClear(previous, point));
                previous = point;
            }
            Assert.Equal(to.X, previous.X);
            Assert.Equal(to.Y, previous.Y);
            Assert.False(map.FindPath(from, to, path, 0));
            Assert.Empty(path);
        }
    }

    [Fact]
    public void ClampStopsBeforeObstacle()
    {
        var map = new BlockMap();
        Assert.True(map.Init(0, 0, 16, 16, 1));
        map.AddRect(5, 0, 1, 10);
        var from = Point(2.5f, 2.5f);
        var result = map.ClampMove(from, Point(8.5f, 2.5f), out bool hit);
        Assert.True(hit);
        Assert.InRange(result.X, 4.9f, 4.999f);
        Assert.False(map.IsBlocked(result));
    }
}
