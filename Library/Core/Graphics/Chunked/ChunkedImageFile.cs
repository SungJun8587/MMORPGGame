using System.Buffers;
using System.Diagnostics;
using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Win32.SafeHandles;

namespace Core.Graphics.Chunked;

public enum ChunkCodec : int { Raw = 0, Deflate = 1 }

/// <summary>
/// 청크(타일) 단위 이미지 파일 포맷.
/// [Header 24B: "CIMG", ver, width, height, chunkSize, codec]
/// [Index: (long offset, int length[, uint CRC32 in V2]) * Columns*Rows] (row-major)
/// [Data : 각 청크 RGBA8, 청크 실제 크기(w*h*4), 필요 시 Deflate]
/// </summary>
public static class ChunkedImageFormat
{
    internal const int Magic = 0x474D4943;   // "CIMG" (little endian)
    internal const int Version = 1;
    internal const int ChecksummedVersion = 2;
    internal const int ChecksummedIndexEntrySize = 16;
    internal const int HeaderSize = 24;
    internal const int IndexEntrySize = 12;

    public delegate void TileProvider(int x, int y, int w, int h, Span<byte> destRgba);

    /// <summary>전체 RGBA 이미지(메모리)에서 타일을 잘라 주는 TileProvider.</summary>
    public static TileProvider FromRgba(byte[] rgba, int imageWidth) => (x, y, w, h, dest) =>
    {
        for (int row = 0; row < h; row++)
            rgba.AsSpan(((y + row) * imageWidth + x) * 4, w * 4).CopyTo(dest.Slice(row * w * 4, w * 4));
    };

    public const int LatestVersion = ChecksummedVersion;
    public const int MaxChunkSize = 4096;
    public const int MaxChunkCount = 1_000_000;

    public static bool IsSupportedVersion(int version) => version is Version or ChecksummedVersion;
    public static bool IsSupportedCodec(ChunkCodec codec) => codec is ChunkCodec.Raw or ChunkCodec.Deflate;
    public static bool SupportsChecksums(int version) => version == ChecksummedVersion;
    internal static int EntrySize(int version) => version switch
    {
        Version => IndexEntrySize,
        ChecksummedVersion => ChecksummedIndexEntrySize,
        _ => throw new InvalidDataException("Unsupported CIMG version.")
    };

    internal static bool TryGrid(int width, int height, int size, out int cols, out int rows)
    {
        cols = rows = 0;
        if (width <= 0 || height <= 0 || size <= 0 || size > MaxChunkSize) return false;
        cols = 1 + (width - 1) / size;
        rows = 1 + (height - 1) / size;
        return (long)cols * rows <= MaxChunkCount;
    }

    public static void Write(string path, int width, int height, int chunkSize,
                             TileProvider provider, ChunkCodec codec = ChunkCodec.Deflate)
        => Write(path, width, height, chunkSize, provider, codec, false);

    public static void Write(string path, int width, int height, int chunkSize,
                             TileProvider provider, ChunkCodec codec, bool includeChecksums)
        => Write(path, width, height, chunkSize, provider,
            new CimgWriterOptions { Codec = codec, Version = includeChecksums ? 2 : 1 });

    public static void Write(string path, int width, int height, int chunkSize,
                             TileProvider provider, CimgWriterOptions options,
                             CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options);
        if (!TryGrid(width, height, chunkSize, out int cols, out int rows))
            throw new ArgumentException("Invalid CIMG dimensions or index limit.");
        if (!IsSupportedVersion(options.Version) || !IsSupportedCodec(options.Codec) ||
            !Enum.IsDefined(options.CompressionLevel))
            throw new ArgumentException("Unsupported CIMG writer options.", nameof(options));
        ct.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(target)!, $".cimg-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536))
            {
                created = true;
                int entrySize = EntrySize(options.Version);
                int count = cols * rows;
                var index = new byte[count * entrySize];
                fs.Position = HeaderSize + (long)index.Length;
                int capacity = checked(Math.Min(width, chunkSize) * Math.Min(height, chunkSize) * 4);
                var tile = ArrayPool<byte>.Shared.Rent(capacity);
                try
                {
                    for (int cy = 0; cy < rows; cy++)
                    for (int cx = 0; cx < cols; cx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int x = cx * chunkSize, y = cy * chunkSize;
                        int w = Math.Min(chunkSize, width - x), h = Math.Min(chunkSize, height - y);
                        int n = w * h * 4;
                        tile.AsSpan(0, n).Clear();
                        provider(x, y, w, h, tile.AsSpan(0, n));
                        ct.ThrowIfCancellationRequested();
                        int idx = cy * cols + cx;
                        long offset = fs.Position;
                        uint crc = SupportsChecksums(options.Version) ? CimgCrc32.Compute(tile.AsSpan(0, n), ct) : 0;
                        if (options.Codec == ChunkCodec.Raw)
                            WriteBlocks(fs, tile, n, ct);
                        else
                        {
                            using var ds = new DeflateStream(fs, options.CompressionLevel, leaveOpen: true);
                            WriteBlocks(ds, tile, n, ct);
                        }
                        int length = checked((int)(fs.Position - offset));
                        if (length <= 0 || (options.Codec == ChunkCodec.Deflate && length > (long)n * 2 + 65536))
                            throw new InvalidDataException("Encoded payload exceeds CIMG limits.");
                        int pos = idx * entrySize;
                        BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(pos), offset);
                        BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(pos + 8), length);
                        if (SupportsChecksums(options.Version))
                            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(pos + 12), crc);
                        options.Progress?.Invoke(new CimgWriteProgress(idx + 1, count));
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(tile); }
                ct.ThrowIfCancellationRequested();
                fs.Position = 0;
                Span<byte> head = stackalloc byte[HeaderSize];
                BinaryPrimitives.WriteInt32LittleEndian(head, Magic);
                BinaryPrimitives.WriteInt32LittleEndian(head[4..], options.Version);
                BinaryPrimitives.WriteInt32LittleEndian(head[8..], width);
                BinaryPrimitives.WriteInt32LittleEndian(head[12..], height);
                BinaryPrimitives.WriteInt32LittleEndian(head[16..], chunkSize);
                BinaryPrimitives.WriteInt32LittleEndian(head[20..], (int)options.Codec);
                fs.Write(head);
                fs.Write(index);
                fs.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, options.Overwrite);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void WriteBlocks(Stream stream, byte[] bytes, int count, CancellationToken ct)
    {
        for (int pos = 0; pos < count;)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(65536, count - pos);
            stream.Write(bytes, pos, n);
            pos += n;
        }
    }

}

/// <summary>
/// 청크 파일 리더. 인덱스는 시작 시 1회 읽어 메모리에 두고,
/// 이후에는 필요한 청크만 RandomAccess 비동기 I/O(핸들 공유, 락 없음)로 읽는다.
/// </summary>
public sealed class ChunkedImageFile : IChunkSource, IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly long[] _offsets;
    private readonly int[] _lengths;
    private readonly ChunkCodec _codec;
    private readonly uint[]? _checksums;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _corrupt = new();
    public int Version { get; }
    public bool HasChecksums => _checksums != null;
    public ChunkCodec Codec => _codec;
    public CimgFileInfo Info => new(Version, Width, Height, ChunkSize, Columns, Rows, Codec, HasChecksums);
    public int CorruptChunkCount => _corrupt.Count;

    public bool TryGetChunkError(ChunkKey key, out string? error)
    {
        if ((uint)key.X >= (uint)Columns || (uint)key.Y >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(key));
        return _corrupt.TryGetValue(key.Y * Columns + key.X, out error);
    }
    private readonly object _lifetime = new();
    private int _activeReads;
    private readonly CimgReadMetrics _metrics = new();

    public CimgReadSnapshot GetReadDiagnostics()
    {
        lock (_lifetime)
            return _metrics.Snapshot(_activeReads, _disposed);
    }
    private bool _disposed;

    private void EnterRead()
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeReads++;
        }
    }

    private void ExitRead(CimgReadSample sample)
    {
        lock (_lifetime)
        {
            _metrics.Record(sample);
            if (--_activeReads == 0 && _disposed)
                _handle.Dispose();
        }
    }

    public int Width { get; }
    public int Height { get; }
    public int ChunkSize { get; }
    public int Columns { get; }
    public int Rows { get; }

    public ChunkedImageFile(string path)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                  FileOptions.Asynchronous | FileOptions.RandomAccess);
        try
        {
            long fileLength = RandomAccess.GetLength(_handle);
            if (fileLength < ChunkedImageFormat.HeaderSize)
                throw new InvalidDataException("Truncated CIMG header.");

            Span<byte> head = stackalloc byte[ChunkedImageFormat.HeaderSize];
            ReadExact(head, 0);
            if (BinaryPrimitives.ReadInt32LittleEndian(head) != ChunkedImageFormat.Magic)
                throw new InvalidDataException("Invalid CIMG magic.");
            Version = BinaryPrimitives.ReadInt32LittleEndian(head[4..]);
            if (!ChunkedImageFormat.IsSupportedVersion(Version))
                throw new InvalidDataException("Unsupported CIMG version.");
            int entrySize = ChunkedImageFormat.EntrySize(Version);

            Width = BinaryPrimitives.ReadInt32LittleEndian(head[8..]);
            Height = BinaryPrimitives.ReadInt32LittleEndian(head[12..]);
            ChunkSize = BinaryPrimitives.ReadInt32LittleEndian(head[16..]);
            _codec = (ChunkCodec)BinaryPrimitives.ReadInt32LittleEndian(head[20..]);
            if (!ChunkedImageFormat.TryGrid(Width, Height, ChunkSize, out int cols, out int rows))
                throw new InvalidDataException("Invalid CIMG dimensions or index limit.");
            if (!ChunkedImageFormat.IsSupportedCodec(_codec))
                throw new InvalidDataException("Unsupported CIMG codec.");
            Columns = cols;
            Rows = rows;
            int count = cols * rows;
            int indexBytes = checked(count * entrySize);
            long dataStart = ChunkedImageFormat.HeaderSize + (long)indexBytes;
            if (dataStart > fileLength)
                throw new InvalidDataException("Truncated CIMG index.");

            var index = new byte[indexBytes];
            ReadExact(index, ChunkedImageFormat.HeaderSize);
            _offsets = new long[count];
            _lengths = new int[count];
            _checksums = Version == ChunkedImageFormat.ChecksummedVersion ? new uint[count] : null;
            var order = new int[count];
            for (int i = 0; i < count; i++)
            {
                int pos = i * entrySize;
                long offset = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(pos));
                int length = BinaryPrimitives.ReadInt32LittleEndian(index.AsSpan(pos + 8));
                int w = Math.Min(ChunkSize, Width - (i % Columns) * ChunkSize);
                int h = Math.Min(ChunkSize, Height - (i / Columns) * ChunkSize);
                int rawBytes = checked(w * h * 4);
                if (offset < dataStart || offset > fileLength ||
                    length <= 0 || length > fileLength - offset)
                    throw new InvalidDataException($"CIMG entry {i}: invalid payload range.");
                if (_codec == ChunkCodec.Raw && length != rawBytes)
                    throw new InvalidDataException($"CIMG entry {i}: invalid raw length.");
                // Resource policy, not a property of the Deflate specification.
                if (_codec == ChunkCodec.Deflate && length > (long)rawBytes * 2 + 65536)
                    throw new InvalidDataException($"CIMG entry {i}: compressed payload exceeds limit.");
                _offsets[i] = offset;
                _lengths[i] = length;
                if (_checksums != null)
                    _checksums[i] = BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(pos + 12));
                order[i] = i;
            }

            // Physical order may differ from logical row-major order.
            Array.Sort(order, (a, b) => _offsets[a].CompareTo(_offsets[b]));
            long previousEnd = dataStart;
            foreach (int i in order)
            {
                if (_offsets[i] < previousEnd)
                    throw new InvalidDataException($"CIMG entry {i}: overlapping payload.");
                previousEnd = _offsets[i] + _lengths[i];
            }
        }
        catch (EndOfStreamException ex)
        {
            _handle.Dispose();
            throw new InvalidDataException("Truncated CIMG metadata.", ex);
        }
        catch { _handle.Dispose(); throw; }
    }

    public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
    {
        if ((uint)key.X >= (uint)Columns || (uint)key.Y >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(key));

        ct.ThrowIfCancellationRequested();
        var sample = new CimgReadSample { Started = Stopwatch.GetTimestamp() };
        EnterRead();
        try
        {
            int idx = key.Y * Columns + key.X;
            if (_corrupt.TryGetValue(idx, out var error))
            {
                sample.Isolated = true;
                throw new InvalidDataException(error);
            }
            int w = Math.Min(ChunkSize, Width - key.X * ChunkSize);
            int h = Math.Min(ChunkSize, Height - key.Y * ChunkSize);
            var buf = ChunkBuffer.Rent(w, h);
            try
            {
                if (_codec == ChunkCodec.Raw)
                {
                    await ReadMeasuredAsync(buf.Memory, _offsets[idx], sample, ct).ConfigureAwait(false);
                }
                else
                {
                    int clen = _lengths[idx];
                    var tmp = ArrayPool<byte>.Shared.Rent(clen);
                    try
                    {
                        await ReadMeasuredAsync(tmp.AsMemory(0, clen), _offsets[idx], sample, ct).ConfigureAwait(false);
                        long start = Stopwatch.GetTimestamp();
                        try { Decode(tmp, clen, buf.Memory, ct); }
                        finally { sample.DecodeTicks += Stopwatch.GetTimestamp() - start; }
                    }
                    finally { ArrayPool<byte>.Shared.Return(tmp); }
                }
                ct.ThrowIfCancellationRequested();
                if (_checksums != null)
                {
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        if (CimgCrc32.Compute(buf.Memory.Span, ct) != _checksums[idx])
                            throw new InvalidDataException("CRC32 mismatch.");
                    }
                    finally { sample.ChecksumTicks += Stopwatch.GetTimestamp() - start; }
                }
                ct.ThrowIfCancellationRequested();
                sample.Success = true;
                sample.DecodedBytes = buf.Memory.Length;
                sample.SuccessPayloadBytes = _lengths[idx];
                return buf;
            }
            catch (EndOfStreamException ex)
            {
                buf.Release();
                string message = _corrupt.GetOrAdd(idx, $"CIMG chunk ({key.X}, {key.Y}): truncated payload.");
                throw new InvalidDataException(message, ex);
            }
            catch (InvalidDataException ex)
            {
                buf.Release();
                string message = _corrupt.GetOrAdd(idx, $"CIMG chunk ({key.X}, {key.Y}): {ex.Message}");
                throw new InvalidDataException(message, ex);
            }
            catch
            {
                buf.Release();
                throw;
            }
        }
        catch (OperationCanceledException) { sample.Cancelled = true; throw; }
        finally { ExitRead(sample); }
    }

    private static void Decode(byte[] compressed, int length, Memory<byte> destination,
                               CancellationToken ct)
    {
        using var ms = new MemoryStream(compressed, 0, length, writable: false);
        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
        int total = 0;
        while (total < destination.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = ds.Read(destination.Span.Slice(total, Math.Min(65536, destination.Length - total)));
            if (n == 0)
                throw new InvalidDataException("CIMG Deflate output is shorter than expected.");
            total += n;
        }
        ct.ThrowIfCancellationRequested();
        if (ds.ReadByte() != -1)
            throw new InvalidDataException("CIMG Deflate output exceeds expected size.");
        ct.ThrowIfCancellationRequested();
    }

    private void ReadExact(Span<byte> dest, long offset)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = RandomAccess.Read(_handle, dest.Slice(total), offset + total);
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }
    }

    private async ValueTask ReadMeasuredAsync(Memory<byte> dest, long offset, CimgReadSample sample, CancellationToken ct)
    {
        int total = 0;
        while (total < dest.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n;
            long start = Stopwatch.GetTimestamp();
            try { n = await RandomAccess.ReadAsync(_handle, dest.Slice(total), offset + total, ct).ConfigureAwait(false); }
            finally { sample.IoTicks += Stopwatch.GetTimestamp() - start; }
            sample.BytesRead += n;
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }
    }

    // Nonblocking: admitted reads finish before the shared handle is closed.
    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeReads == 0) _handle.Dispose();
        }
    }
}
