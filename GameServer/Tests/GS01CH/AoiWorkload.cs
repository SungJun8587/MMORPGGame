using System.Diagnostics;
using Game.ZoneCore;
using static Game.Server.Stress.Program;

namespace Game.Server.Stress;

// Small independent oracle tests partially overlapping old/new view rectangles,
// in addition to the larger actual FieldZone+MonsterSystem hotspot workload.
internal sealed class AoiWorkload
{
    private sealed class Probe(ulong id, bool watcher) : ZoneEntity(id, watcher ? EntityType.Player : EntityType.Monster)
    {
        public bool Watcher => watcher;
        public readonly HashSet<ulong> Seen = new();
        public int DuplicateEnters, UnexpectedLeaves;
        protected override bool IsAoiWatcher() => Watcher;
        protected override void OnAoiEnter(ZoneEntity other)
        {
            if (!Seen.Add(other.Id)) ++DuplicateEnters;
        }
        protected override void OnAoiLeave(ZoneEntity other)
        {
            if (!Seen.Remove(other.Id)) ++UnexpectedLeaves;
        }
    }

    private readonly GridAOI<Probe> _grid = new();

    public AoiWorkload() => Check(_grid.Init(0, 0, 128, 128, 16, viewCells: 1, hysteresis: 0), "AOI init failed.");

    private static int Cell(float p) => (int)(p / 16);

    private static bool Expected(Probe a, Probe b) => a != b && (a.Watcher || b.Watcher) &&
        Math.Abs(Cell(a.Pos.X) - Cell(b.Pos.X)) <= 1 && Math.Abs(Cell(a.Pos.Y) - Cell(b.Pos.Y)) <= 1;

    private static void Verify(List<Probe> entities)
    {
        foreach (Probe a in entities)
        {
            Check(a.DuplicateEnters == 0 && a.UnexpectedLeaves == 0, "AOI duplicate or unexpected notification.");
            Check(a.Seen.SetEquals(entities.Where(b => Expected(a, b)).Select(b => b.Id)), "AOI view differs from brute-force oracle.");
        }
    }

    public WorkResult Run(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        const int count = 128, moves = 64;
        var entities = new List<Probe>(count);
        Check(_grid.EntityCount == 0, "AOI retained entities.");
        for (int i = 0; i < count; ++i)
        {
            var p = new Probe((ulong)i + 1, i % 7 == 0);
            p.SetStartPos(new Vec2(2 + i % 8 * 16, 2 + i / 8 % 8 * 16));
            Check(_grid.Add(p), "AOI add failed.");
            entities.Add(p);
        }
        Verify(entities);
        for (int i = 0; i < moves; ++i)
        {
            ct.ThrowIfCancellationRequested();
            Probe p = entities[(i * 7) % count];
            int x = Cell(p.Pos.X), y = Cell(p.Pos.Y);
            // Adjacent cell moves overlap; every fourth move is a full teleport.
            int nx = (x + (i % 4 == 0 ? 4 : 1)) % 8;
            int ny = (y + (i % 4 == 0 ? 4 : 0)) % 8;
            // A standalone grid does not set the field-zone registration flag;
            // update the synthetic entity's position before calling GridAOI.Update.
            p.SetStartPos(new Vec2(2 + nx * 16, 2 + ny * 16));
            Check(_grid.Update(p), "AOI cell change missing.");
            Verify(entities);
        }
        for (int i = entities.Count - 1; i >= 0; --i)
        {
            Probe p = entities[i];
            _grid.Remove(p);
            Check(p.Seen.Count == 0 && p.DuplicateEnters == 0 && p.UnexpectedLeaves == 0, "AOI removed entity retained neighbors.");
            entities.RemoveAt(i);
        }
        Check(_grid.EntityCount == 0, "AOI did not drain.");
        return new("aoi-oracle", count * 2L + moves, watch.Elapsed.TotalMilliseconds,
            new() { ["moves"] = moves, ["entities"] = _grid.EntityCount });
    }
}
