using System.IO.Compression;

namespace Core.Graphics.Chunked;

public sealed record CimgWriterOptions
{
    public int Version { get; init; } = ChunkedImageFormat.LatestVersion;
    public ChunkCodec Codec { get; init; } = ChunkCodec.Deflate;
    public CompressionLevel CompressionLevel { get; init; } = CompressionLevel.Fastest;
    public bool Overwrite { get; init; } = true;
    public Action<CimgWriteProgress>? Progress { get; init; }
}

public readonly record struct CimgWriteProgress(int CompletedChunks, int TotalChunks);
public readonly record struct CimgFileInfo(int Version, int Width, int Height, int ChunkSize,
    int Columns, int Rows, ChunkCodec Codec, bool HasChecksums);
