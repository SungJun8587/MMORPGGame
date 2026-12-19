namespace Core.Graphics.Chunked;

/// <summary>Level zero is full resolution. Coordinates identify the same world region at every level.</summary>
public readonly record struct LodChunkKey(ChunkKey Key, int Level);

/// <summary>Pixel bounds in the level-zero coordinate system.</summary>
public readonly record struct LodChunkBounds(int X, int Y, int Width, int Height);

/// <summary>Immutable catalog of aligned, independently streamed resolution levels.
/// Sources are borrowed; the caller owns their lifetime. Use separate caches per level.</summary>
public sealed class LodChunkSource
{
    private readonly IChunkSource[] _levels;
    public int LevelCount => _levels.Length;
    public int Width { get; }
    public int Height { get; }
    public int ChunkSize { get; }
    public int Columns { get; }
    public int Rows { get; }

    public LodChunkSource(params IChunkSource[] levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Length is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(levels));
        _levels = (IChunkSource[])levels.Clone();
        var full = _levels[0] ?? throw new ArgumentException("Null source.", nameof(levels));
        Width = full.Width;
        Height = full.Height;
        ChunkSize = full.ChunkSize;
        if (Width <= 0 || Height <= 0 || ChunkSize <= 0)
            throw new ArgumentException("Invalid source geometry.", nameof(levels));
        Columns = CeilDiv(Width, ChunkSize);
        Rows = CeilDiv(Height, ChunkSize);
        for (int i = 0; i < _levels.Length; i++)
        {
            var source = _levels[i] ?? throw new ArgumentException("Null source.", nameof(levels));
            int scale = 1 << i;
            if (ChunkSize % scale != 0 ||
                source.ChunkSize != ChunkSize / scale ||
                source.Width != CeilDiv(Width, scale) ||
                source.Height != CeilDiv(Height, scale) ||
                source.Columns != Columns || source.Rows != Rows)
                throw new ArgumentException($"Misaligned LOD level {i}.", nameof(levels));
        }
    }

    private static int CeilDiv(int value, int divisor) => 1 + (value - 1) / divisor;

    public IChunkSource GetSource(int level)
    {
        if ((uint)level >= (uint)_levels.Length)
            throw new ArgumentOutOfRangeException(nameof(level));
        return _levels[level];
    }

    public LodChunkBounds GetWorldBounds(ChunkKey key)
    {
        if ((uint)key.X >= (uint)Columns || (uint)key.Y >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(key));
        int x = checked(key.X * ChunkSize), y = checked(key.Y * ChunkSize);
        return new(x, y, Math.Min(ChunkSize, Width - x), Math.Min(ChunkSize, Height - y));
    }

    public LodChunkBounds GetPixelBounds(LodChunkKey key)
    {
        var source = GetSource(key.Level);
        var world = GetWorldBounds(key.Key);
        int scale = 1 << key.Level;
        return new(world.X / scale, world.Y / scale,
            CeilDiv(world.Width, scale), CeilDiv(world.Height, scale));
    }

    /// <summary>Returns one owned buffer reference. Rejects malformed source output.</summary>
    public async ValueTask<ChunkBuffer> ReadChunkAsync(LodChunkKey key, CancellationToken ct = default)
    {
        var bounds = GetPixelBounds(key);
        ct.ThrowIfCancellationRequested();
        var buffer = await GetSource(key.Level).ReadChunkAsync(key.Key, ct).ConfigureAwait(false);
        if (buffer is null) throw new InvalidDataException("Null LOD buffer.");
        try
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.Width != bounds.Width || buffer.Height != bounds.Height)
                throw new InvalidDataException("LOD buffer dimensions do not match the catalog.");
            return buffer;
        }
        catch
        {
            buffer.Release();
            throw;
        }
    }
}
