namespace Core.Graphics.Chunked;

/// <summary>Camera coordinates and velocity are in source pixels; time is in seconds.
/// One planner per camera, called serially by its owner. Reset on source/zone change.</summary>
public sealed class DirectionalPrefetchPlanner
{
    private IChunkSource? _source;
    private double _x, _y, _time, _vx, _vy;
    private bool _initialized;

    public void Reset()
    {
        _source = null;
        _initialized = false;
        _vx = _vy = 0;
    }

    public DirectionalPrefetchPlan Update(IChunkSource source,
        double x, double y, double width, double height, double seconds,
        int baseRing = 1, int maxAheadChunks = 3, int maxPrefetch = 128)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!double.IsFinite(seconds) || baseRing < 0 || baseRing > 4 ||
            maxAheadChunks < 0 || maxAheadChunks > 8 || maxPrefetch < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds));

        var current = ChunkGrid.SplitChunks(source, x, y, width, height, baseRing);
        double cx = x + width * .5, cy = y + height * .5;
        double dt = seconds - _time, dx = cx - _x, dy = cy - _y;
        double cs = source.ChunkSize;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        bool reset = !_initialized || !ReferenceEquals(source, _source) ||
            dt < .0001 || dt > 1 || distance > cs * 4;
        if (reset || distance < cs * .002)
            _vx = _vy = 0;
        else
        {
            double alpha = 1 - Math.Exp(-dt / .15);
            double sx = dx / dt, sy = dy / dt;
            // Reversal must not keep predicting in the old direction.
            if (sx * _vx + sy * _vy < 0) { _vx = _vy = 0; alpha = 1; }
            _vx += (sx - _vx) * alpha;
            _vy += (sy - _vy) * alpha;
        }
        _source = source;
        _initialized = true;
        _x = cx; _y = cy; _time = seconds;

        double ax = _vx * .35, ay = _vy * .35;
        double length = Math.Sqrt(ax * ax + ay * ay);
        double cap = cs * maxAheadChunks;
        if (!double.IsFinite(length) || length < cs * .05 || cap == 0)
            ax = ay = 0;
        else if (length > cap) { ax *= cap / length; ay *= cap / length; }

        var seen = new HashSet<ChunkKey>(current.Visible);
        var candidates = new List<ChunkKey>();
        void Add(IEnumerable<ChunkKey> keys)
        {
            foreach (var key in keys)
                if (seen.Add(key)) candidates.Add(key);
        }
        Add(current.Prefetch);
        if (current.Visible.Count > 0 && (ax != 0 || ay != 0) && maxPrefetch > 0)
        {
            // Sample along the path, not just at the endpoint.
            int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(ax), Math.Abs(ay)) / cs));
            for (int i = 1; i <= steps; i++)
            {
                var ahead = ChunkGrid.SplitChunks(source, x + ax * i / steps,
                    y + ay * i / steps, width, height, 0);
                Add(ahead.Visible);
            }
        }
        double Score(ChunkKey k)
        {
            double px = (k.X + .5) * cs - cx - ax;
            double py = (k.Y + .5) * cs - cy - ay;
            return px * px + py * py;
        }
        candidates.Sort((a, b) =>
        {
            int cmp = Score(a).CompareTo(Score(b));
            if (cmp != 0) return cmp;
            cmp = a.Y.CompareTo(b.Y);
            return cmp != 0 ? cmp : a.X.CompareTo(b.X);
        });
        if (candidates.Count > maxPrefetch)
            candidates.RemoveRange(maxPrefetch, candidates.Count - maxPrefetch);
        return new(current.Visible, candidates, ax, ay, reset);
    }
}

public sealed record DirectionalPrefetchPlan(
    IReadOnlyList<ChunkKey> Visible, IReadOnlyList<ChunkKey> Prefetch,
    double LookAheadX, double LookAheadY, bool PredictionReset);
