namespace Core.Graphics.Chunked;

public interface IChunkSource
{
    int Width { get; }
    int Height { get; }
    int ChunkSize { get; }
    int Columns { get; }
    int Rows { get; }

    /// <summary>refCount=1 인 버퍼를 반환. 소유권은 호출자(로더)로 넘어간다.</summary>
    ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct);
}

