namespace Core.Graphics.Chunked;

/// <summary>One selector per camera/catalog. Input is physical screen pixels per level-zero pixel.
/// Desired level only; the renderer must retain its current resident fallback until ready.</summary>
public sealed class LodSelector
{
    public int MinLevel { get; }
    public int MaxLevel { get; }
    public double Hysteresis { get; }
    public int? CurrentLevel { get; private set; }

    public LodSelector(LodChunkSource source, int minLevel = 0,
        int? maxLevel = null, double hysteresis = 0.15)
    {
        ArgumentNullException.ThrowIfNull(source);
        int max = maxLevel ?? source.LevelCount - 1;
        if (minLevel < 0 || max < minLevel || max >= source.LevelCount)
            throw new ArgumentOutOfRangeException(nameof(maxLevel));
        if (!double.IsFinite(hysteresis) || hysteresis < 0 || hysteresis >= 0.5)
            throw new ArgumentOutOfRangeException(nameof(hysteresis));
        MinLevel = minLevel;
        MaxLevel = max;
        Hysteresis = hysteresis;
    }

    public int Select(double pixelsPerFullPixel)
    {
        if (!double.IsFinite(pixelsPerFullPixel) || pixelsPerFullPixel <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelsPerFullPixel));
        int level = CurrentLevel ?? MinLevel;
        if (CurrentLevel is null)
        {
            while (level < MaxLevel && pixelsPerFullPixel <= Boundary(level))
                level++;
        }
        else
        {
            while (level > MinLevel &&
                pixelsPerFullPixel > Boundary(level - 1) * (1 + Hysteresis))
                level--;
            while (level < MaxLevel &&
                pixelsPerFullPixel <= Boundary(level) * (1 - Hysteresis))
                level++;
        }
        CurrentLevel = level;
        return level;
    }

    /// <summary>Use the more demanding axis for nonuniform projection.</summary>
    public int SelectProjected(double screenWidth, double screenHeight, LodChunkBounds bounds)
    {
        if (!double.IsFinite(screenWidth) || screenWidth <= 0 ||
            !double.IsFinite(screenHeight) || screenHeight <= 0 ||
            bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(screenWidth));
        return Select(Math.Max(screenWidth / bounds.Width, screenHeight / bounds.Height));
    }

    private static double Boundary(int finerLevel) => 1.0 / (1 << (finerLevel + 1));
    public void Reset() => CurrentLevel = null;
}
