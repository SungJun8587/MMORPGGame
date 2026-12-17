namespace Core.Graphics.Chunked;

/// <summary>Owns one buffer reference. Do not dispose concurrently with pixel access.
/// Use Retain() to give another worker its own lease. Pixel views must not outlive this lease.</summary>
public sealed class ChunkLease : IDisposable
{
    private ChunkBuffer? _buffer;

    internal ChunkLease(ChunkBuffer ownedBuffer) => _buffer = ownedBuffer;

    private ChunkBuffer Buffer => Volatile.Read(ref _buffer)
        ?? throw new ObjectDisposedException(nameof(ChunkLease));

    public long ContentRevision => Buffer.ContentRevision;
    public int Width => Buffer.Width;
    public int Height => Buffer.Height;
    public int Stride => Buffer.Stride;
    public int ByteLength => Buffer.ByteLength;
    public ReadOnlyMemory<byte> Memory => Buffer.Memory;
    public ReadOnlySpan<byte> Span => Buffer.Span;

    public ChunkLease Retain() => Buffer.AcquireLease();

    public void Dispose() => Interlocked.Exchange(ref _buffer, null)?.Release();
}
