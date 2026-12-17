using System.Buffers;

namespace Core.Graphics.Chunked;

/// <summary>청크 좌표(타일 열/행).</summary>
public readonly record struct ChunkKey(int X, int Y);

/// <summary>
/// RGBA8 청크 픽셀 버퍼. ArrayPool 기반, 참조 카운트로 수명 관리.
/// 캐시가 1개 참조를 보유하고, 사용자는 TryGet으로 얻은 뒤 반드시 Release() 한다.
/// </summary>
public sealed class ChunkBuffer
{
    private byte[]? _array;
    private int _refs = 1;
    private static long _nextRevision;
    public long ContentRevision { get; } = Interlocked.Increment(ref _nextRevision);

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public int ByteLength { get; }
    public int RentedByteLength { get; }
    public int ReferenceCount => Math.Max(0, Volatile.Read(ref _refs));

    private ChunkBuffer(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        ByteLength = checked(width * height * 4);
        _array = ArrayPool<byte>.Shared.Rent(ByteLength);
        RentedByteLength = _array.Length;
        ChunkMemoryTracker.OnRent(RentedByteLength, ByteLength);
    }

    /// <summary>refCount=1 로 시작. 내용은 초기화되지 않음(호출자가 전부 채워야 함).</summary>
    public static ChunkBuffer Rent(int width, int height) => new(width, height);

    /// <summary>Caller must hold an owned reference for the entire use of this memory.</summary>
    public Memory<byte> Memory =>
        (Volatile.Read(ref _array) ?? throw new ObjectDisposedException(nameof(ChunkBuffer))).AsMemory(0, ByteLength);

    public ReadOnlySpan<byte> Span =>
        (Volatile.Read(ref _array) ?? throw new ObjectDisposedException(nameof(ChunkBuffer))).AsSpan(0, ByteLength);

    /// <summary>이미 해제(0)된 버퍼는 되살리지 않는다.</summary>
    public bool TryAddRef()
    {
        int c;
        do
        {
            c = Volatile.Read(ref _refs);
            if (c <= 0) return false;
            if (c == int.MaxValue) throw new OverflowException();
        } while (Interlocked.CompareExchange(ref _refs, c + 1, c) != c);
        ChunkMemoryTracker.OnAddReference();
        return true;
    }

    /// <summary>Acquire an independent owned reference. Caller must Release it.</summary>
    public ChunkBuffer Retain()
    {
        if (!TryAddRef()) throw new ObjectDisposedException(nameof(ChunkBuffer));
        return this;
    }

    /// <summary>Acquire an independent disposable reference.</summary>
    public ChunkLease AcquireLease()
    {
        var lease = new ChunkLease(this);
        if (!TryAddRef()) throw new ObjectDisposedException(nameof(ChunkBuffer));
        return lease;
    }

    public void Release()
    {
        int c;
        do
        {
            c = Volatile.Read(ref _refs);
            if (c <= 0) throw new InvalidOperationException("ChunkBuffer already released.");
        } while (Interlocked.CompareExchange(ref _refs, c - 1, c) != c);
        ChunkMemoryTracker.OnReleaseReference();
        if (c != 1) return;
        var a = Interlocked.Exchange(ref _array, null);
        if (a != null)
        {
            ArrayPool<byte>.Shared.Return(a);
            ChunkMemoryTracker.OnReturn(RentedByteLength, ByteLength);
        }
    }
}
