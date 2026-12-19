namespace Core.Graphics.Chunked;

public readonly record struct LodPresentation(ChunkKey Key, int? DisplayLevel, int? RequestLevel);

/// <summary>Render-thread planner. Input order is visible priority. Readiness must describe
/// complete, drawable GPU residents, not CPU buffers or partial uploads.
/// Caller protects selected residents until draw submission. No texture IDs are retained.</summary>
public sealed class LodPromotionPlanner
{
    private readonly LodChunkSource _source;
    private Dictionary<ChunkKey, int> _displayed = new();

    public LodPromotionPlanner(LodChunkSource source)
        => _source = source ?? throw new ArgumentNullException(nameof(source));

    public void Reset() => _displayed.Clear();

    /// <summary>Plan once per frame, after readiness is stable. Missing coverage is requested
    /// before refinements. Promotion limit counts changes to finer levels, not first coverage
    /// or emergency fallback. Returned requests are ordered globally by coverage first.</summary>
    public LodPromotionFrame Plan(IEnumerable<ChunkKey> visible, int desiredLevel,
        Func<LodChunkKey, bool> isResident, int maxPromotions = 2)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(isResident);
        _source.GetSource(desiredLevel);
        if (maxPromotions < 0) throw new ArgumentOutOfRangeException(nameof(maxPromotions));
        var next = new Dictionary<ChunkKey, int>();
        var seen = new HashSet<ChunkKey>();
        var entries = new List<LodPresentation>();
        var coverage = new List<LodChunkKey>();
        var refinement = new List<LodChunkKey>();
        int promotions = 0;
        int coarse = _source.LevelCount - 1;
        foreach (var key in visible)
        {
            _source.GetWorldBounds(key);
            if (!seen.Add(key)) continue;
            // Sample each level once; callbacks must not upload or mutate residency.
            int mask = 0;
            for (int level = 0; level <= coarse; level++)
                if (isResident(new(key, level))) mask |= 1 << level;
            bool Ready(int level) => (mask & (1 << level)) != 0;
            int? display = null;
            bool retained = _displayed.TryGetValue(key, out int old) && Ready(old);
            if (retained)
            {
                display = old;
                if (old > desiredLevel && promotions < maxPromotions && Ready(old - 1))
                {
                    display = old - 1;
                    promotions++;
                }
                else if (old < desiredLevel && Ready(desiredLevel))
                    display = desiredLevel;
            }
            else
            {
                // Prefer desired, then coarser, then any finer resident for emergency coverage.
                for (int level = desiredLevel; level <= coarse && display is null; level++)
                    if (Ready(level)) display = level;
                for (int level = desiredLevel - 1; level >= 0 && display is null; level--)
                    if (Ready(level)) display = level;
            }
            int? request = null;
            if (display is null)
            {
                request = coarse;
                coverage.Add(new(key, coarse));
            }
            else
            {
                next.Add(key, display.Value);
                int target = display.Value > desiredLevel ? display.Value - 1 : desiredLevel;
                if (target != display.Value && !Ready(target))
                {
                    request = target;
                    refinement.Add(new(key, target));
                }
            }
            entries.Add(new(key, display, request));
        }
        coverage.AddRange(refinement);
        var result = new LodPromotionFrame(entries.AsReadOnly(), coverage.AsReadOnly(), promotions);
        _displayed = next;
        return result;
    }
}

public sealed record LodPromotionFrame(
    IReadOnlyList<LodPresentation> Presentations,
    IReadOnlyList<LodChunkKey> Requests,
    int Promotions);
