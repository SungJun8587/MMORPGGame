using System.Runtime.InteropServices;

namespace Core.Graphics.Chunked;

/// <summary>타일 ID 맵. tile id 0 = 빈 칸, id k(k≥1) = 타일셋의 (k-1)번째 타일.</summary>
public interface ITileMapData
{
    int Width { get; }        // 타일 수
    int Height { get; }
    int LayerCount { get; }
    ushort GetTile(int layer, int x, int y);
}

public sealed class ArrayTileMapData : ITileMapData
{
    private readonly ushort[][] _layers;
    public int Width { get; }
    public int Height { get; }
    public int LayerCount => _layers.Length;

    public ArrayTileMapData(int width, int height, ushort[][] layers)
    {
        Width = width; Height = height; _layers = layers;
    }

    public ushort GetTile(int layer, int x, int y) => _layers[layer][y * Width + x];
    public void SetTile(int layer, int x, int y, ushort id) => _layers[layer][y * Width + x] = id;
}

/// <summary>디코드가 끝난 RGBA 타일셋 아틀라스. 타일별 불투명 여부를 한 번만 계산해 둔다.</summary>
public sealed class TileSet
{
    public byte[] Rgba { get; }
    public int ImageWidth { get; }
    public int TileSize { get; }
    public int Columns { get; }
    public int TileCount { get; }
    public bool[] Opaque { get; }

    public TileSet(byte[] rgba, int imageWidth, int imageHeight, int tileSize)
    {
        Rgba = rgba; ImageWidth = imageWidth; TileSize = tileSize;
        Columns = imageWidth / tileSize;
        TileCount = Columns * (imageHeight / tileSize);
        Opaque = new bool[TileCount];

        for (int i = 0; i < TileCount; i++)
        {
            int sx = (i % Columns) * tileSize, sy = (i / Columns) * tileSize;
            bool opaque = true;
            for (int r = 0; r < tileSize && opaque; r++)
            {
                var row = rgba.AsSpan(((sy + r) * imageWidth + sx) * 4, tileSize * 4);
                for (int p = 3; p < row.Length; p += 4)
                    if (row[p] != 255) { opaque = false; break; }
            }
            Opaque[i] = opaque;
        }
    }
}

/// <summary>
/// 타일 맵을 청크(tilesPerChunk × tilesPerChunk 타일) 단위 RGBA 이미지로 합성(bake)하는 IChunkSource.
/// - 타일 한 줄 단위 Span 복사, 불투명 타일은 블렌딩 없이 memcpy
/// - 완전히 빈 청크는 IsChunkEmpty 로 미리 걸러 로딩/텍스처를 아예 만들지 않음
/// - 편집 시 Invalidate 로 해당 청크만 다시 bake
/// </summary>
public sealed class TileMapChunkSource : IChunkSource
{
    private readonly ITileMapData _map;
    private readonly TileSet _set;
    private readonly int _tilesPerChunk;
    private readonly int[] _stamp;          // 청크별 편집 스탬프
    private readonly sbyte[] _emptyState;   // 0=미확인, 1=빈 청크, 2=내용 있음

    public int Width { get; }
    public int Height { get; }
    public int ChunkSize { get; }
    public int Columns { get; }
    public int Rows { get; }

    public TileMapChunkSource(ITileMapData map, TileSet tileSet, int tilesPerChunk = 16)
    {
        _map = map; _set = tileSet; _tilesPerChunk = tilesPerChunk;
        Width = map.Width * tileSet.TileSize;
        Height = map.Height * tileSet.TileSize;
        ChunkSize = tilesPerChunk * tileSet.TileSize;
        Columns = (map.Width + tilesPerChunk - 1) / tilesPerChunk;
        Rows = (map.Height + tilesPerChunk - 1) / tilesPerChunk;
        _stamp = new int[Columns * Rows];
        _emptyState = new sbyte[Columns * Rows];
    }

    /// <summary>맵 데이터를 바꾼 "뒤에" 호출. 반환된 키로 cache.Remove 후 loader.Request 를 다시 호출한다.</summary>
    public ChunkKey Invalidate(int tileX, int tileY)
    {
        var key = new ChunkKey(tileX / _tilesPerChunk, tileY / _tilesPerChunk);
        int idx = key.Y * Columns + key.X;
        Interlocked.Increment(ref _stamp[idx]);
        Volatile.Write(ref _emptyState[idx], 0);
        return key;
    }

    public bool IsChunkEmpty(ChunkKey key)
    {
        int idx = key.Y * Columns + key.X;
        sbyte s = Volatile.Read(ref _emptyState[idx]);
        if (s != 0) return s == 1;

        int tx0 = key.X * _tilesPerChunk, ty0 = key.Y * _tilesPerChunk;
        int tw = Math.Min(_tilesPerChunk, _map.Width - tx0), th = Math.Min(_tilesPerChunk, _map.Height - ty0);
        bool empty = true;
        for (int l = 0; l < _map.LayerCount && empty; l++)
        for (int y = 0; y < th && empty; y++)
        for (int x = 0; x < tw; x++)
            if (_map.GetTile(l, tx0 + x, ty0 + y) != 0) { empty = false; break; }

        Volatile.Write(ref _emptyState[idx], (sbyte)(empty ? 1 : 2));
        return empty;
    }

    // bake 는 순수 CPU 작업이라 동기 완료(ValueTask 할당 없음). 로더 워커 스레드에서 실행된다.
    public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
    {
        if ((uint)key.X >= (uint)Columns || (uint)key.Y >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(key));

        int idx = key.Y * Columns + key.X;
        int tx0 = key.X * _tilesPerChunk, ty0 = key.Y * _tilesPerChunk;
        int tw = Math.Min(_tilesPerChunk, _map.Width - tx0), th = Math.Min(_tilesPerChunk, _map.Height - ty0);
        var buf = ChunkBuffer.Rent(tw * _set.TileSize, th * _set.TileSize);
        try
        {
            int stamp;
            do
            {
                ct.ThrowIfCancellationRequested();
                stamp = Volatile.Read(ref _stamp[idx]);
                Bake(buf, tx0, ty0, tw, th);
            } while (stamp != Volatile.Read(ref _stamp[idx]));   // bake 중 편집됐으면 다시
            return new ValueTask<ChunkBuffer>(buf);
        }
        catch
        {
            buf.Release();
            throw;
        }
    }

    private void Bake(ChunkBuffer buf, int tx0, int ty0, int tw, int th)
    {
        int ts = _set.TileSize;
        var dst = buf.Memory.Span;
        dst.Clear();

        for (int l = 0; l < _map.LayerCount; l++)
        for (int ty = 0; ty < th; ty++)
        for (int tx = 0; tx < tw; tx++)
        {
            int id = _map.GetTile(l, tx0 + tx, ty0 + ty);
            if (id == 0) continue;
            int ti = id - 1;
            if ((uint)ti >= (uint)_set.TileCount) continue;
            BlitTile(dst, buf.Width, tx * ts, ty * ts, ti);
        }
    }

    private void BlitTile(Span<byte> dst, int dstWidth, int px, int py, int tileIndex)
    {
        int ts = _set.TileSize;
        int sx = (tileIndex % _set.Columns) * ts, sy = (tileIndex / _set.Columns) * ts;
        bool opaque = _set.Opaque[tileIndex];

        for (int r = 0; r < ts; r++)
        {
            var s = _set.Rgba.AsSpan(((sy + r) * _set.ImageWidth + sx) * 4, ts * 4);
            var d = dst.Slice(((py + r) * dstWidth + px) * 4, ts * 4);

            if (opaque) { s.CopyTo(d); continue; }

            var s32 = MemoryMarshal.Cast<byte, uint>(s);
            var d32 = MemoryMarshal.Cast<byte, uint>(d);
            for (int i = 0; i < ts; i++)
            {
                int o = i * 4;
                int sa = s[o + 3];
                if (sa == 0) continue;
                int da = d[o + 3];
                if (sa == 255 || da == 0) { d32[i] = s32[i]; continue; }

                int ia = 255 - sa;
                int oa = sa * 255 + da * ia;                       // 결과 알파 * 255
                d[o]     = (byte)((s[o]     * sa * 255 + d[o]     * da * ia) / oa);
                d[o + 1] = (byte)((s[o + 1] * sa * 255 + d[o + 1] * da * ia) / oa);
                d[o + 2] = (byte)((s[o + 2] * sa * 255 + d[o + 2] * da * ia) / oa);
                d[o + 3] = (byte)((oa + 127) / 255);
            }
        }
    }
}
