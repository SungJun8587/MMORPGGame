using System;
using System.Collections.Generic;
using GameViewer.Core.Data;
using GameViewer.Core.Logic;

static class Program
{
    static int Main()
    {
        int failures = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS " + name); }
            catch (Exception e) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + e.Message); }
        }
        static void Require(bool ok) { if (!ok) throw new InvalidOperationException("Assertion failed"); }
        var empty = new RoutePlanner(new List<BlockRow>(), 0, 0, 100, 100);
        var wall = new RoutePlanner(new List<BlockRow> { new BlockRow { X=40, Y=30, W=10, H=40 } }, 0, 0, 100, 100);
        Check("direct", () => { var r=empty.FindVerified(10,10,80,80); Require(r != null && r.Count == 1 && r[0].X == 80 && r[0].Y == 80); });
        Check("invalid coordinates", () => { Require(empty.FindVerified(float.NaN,10,80,80)==null); Require(empty.FindVerified(10,10,float.PositiveInfinity,80)==null); Require(!empty.CanTraverse(10,10,100,80)); });
        Check("wall blocks direct", () => Require(!wall.CanTraverse(10,50,90,50)));
        void Verify(List<RoutePoint> r) { Require(r != null && r.Count > 1); float x=10,y=50; foreach(var q in r) { Require(wall.CanTraverse(x,y,q.X,q.Y)); x=q.X; y=q.Y; } Require(x==90 && y==50); }
        Check("wall detour", () => Verify(wall.FindVerified(10,50,90,50)));
        Check("cache isolation", () => { var r=wall.FindVerified(10,50,90,50); Verify(r); r.Clear(); Verify(wall.FindVerified(10,50,90,50)); });
        Check("road change", () => { wall.SetRoad((x,y)=>false); Verify(wall.FindVerified(10,50,90,50)); });
        Check("bounded reconnect retries", () => {
            var p = new ReconnectPolicy(); long now = 100;
            foreach (int delay in new[] {1000, 2000, 4000, 8000, 10000}) {
                Require(p.OnFailure(now)); Require(p.RemainingMs(now) == delay);
                Require(!p.TryTake(now + delay - 1)); now += delay;
                Require(p.TryTake(now)); Require(!p.TryTake(now));
            }
            Require(!p.OnFailure(now) && p.Exhausted); p.Reset(); Require(p.Attempt == 0 && !p.Waiting);
        });
        Console.WriteLine(RoutePlanner.VerifiedMetrics());
        return failures == 0 ? 0 : 1;
    }
}
