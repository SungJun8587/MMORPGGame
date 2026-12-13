// SpanWriter.cs : 바이트 버퍼에 경계를 검사하며 차례로 쓰기.
using System;
using System.Buffers.Binary;
using System.Text;

namespace Core.Util;

/// <summary>
/// 패킷 본문 같은 바이트 버퍼를 앞에서부터 채운다. 숫자는 리틀 엔디안(C++ CBufferWriter 와 같은 배치), 문자열은 [바이트 수:ushort][UTF-8] 이다.
/// 공간이 모자라면 예외 없이 false 를 돌려주며, 한 번 실패하면 이후 쓰기도 모두 실패한다(중간이 빠진 패킷이 만들어지지 않는다).
/// 여러 값을 이어 쓴 뒤 <see cref="Failed"/>를 한 번만 확인해도 된다. ref struct 이므로 다른 메서드에는 ref 로 넘긴다.
/// </summary>
public ref struct SpanWriter
{
    private readonly Span<byte> _buf;
    private int _pos;
    private bool _failed;

    public SpanWriter(Span<byte> buffer)
    {
        _buf = buffer;
        _pos = 0;
        _failed = false;
    }

    /// <summary>지금까지 쓴 바이트 수.</summary>
    public readonly int Length => _pos;
    public readonly int Remaining => _buf.Length - _pos;
    public readonly bool Failed => _failed;
    public readonly ReadOnlySpan<byte> Written => _buf.Slice(0, _pos);

    /// <summary>length 바이트를 확보해 span 으로 돌려준다. 개수나 크기처럼 나중에 채울 자리에 쓴다(확보한 자리는 호출자가 모두 채운다).</summary>
    public bool TryReserve(int length, out Span<byte> span)
    {
        if (_failed || (uint)length > (uint)Remaining)
        {
            _failed = true;
            span = default;
            return false;
        }
        span = _buf.Slice(_pos, length);
        _pos += length;
        return true;
    }

    public bool WriteByte(byte value)
    {
        if (!TryReserve(1, out Span<byte> s)) return false;
        s[0] = value;
        return true;
    }

    public bool WriteSByte(sbyte value) => WriteByte(unchecked((byte)value));
    public bool WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public bool WriteInt16(short value)
    {
        if (!TryReserve(2, out Span<byte> s)) return false;
        BinaryPrimitives.WriteInt16LittleEndian(s, value);
        return true;
    }

    public bool WriteUInt16(ushort value)
    {
        if (!TryReserve(2, out Span<byte> s)) return false;
        BinaryPrimitives.WriteUInt16LittleEndian(s, value);
        return true;
    }

    public bool WriteInt32(int value)
    {
        if (!TryReserve(4, out Span<byte> s)) return false;
        BinaryPrimitives.WriteInt32LittleEndian(s, value);
        return true;
    }

    public bool WriteUInt32(uint value)
    {
        if (!TryReserve(4, out Span<byte> s)) return false;
        BinaryPrimitives.WriteUInt32LittleEndian(s, value);
        return true;
    }

    public bool WriteInt64(long value)
    {
        if (!TryReserve(8, out Span<byte> s)) return false;
        BinaryPrimitives.WriteInt64LittleEndian(s, value);
        return true;
    }

    public bool WriteUInt64(ulong value)
    {
        if (!TryReserve(8, out Span<byte> s)) return false;
        BinaryPrimitives.WriteUInt64LittleEndian(s, value);
        return true;
    }

    public bool WriteSingle(float value)
    {
        if (!TryReserve(4, out Span<byte> s)) return false;
        BinaryPrimitives.WriteSingleLittleEndian(s, value);
        return true;
    }

    public bool WriteDouble(double value)
    {
        if (!TryReserve(8, out Span<byte> s)) return false;
        BinaryPrimitives.WriteDoubleLittleEndian(s, value);
        return true;
    }

    /// <summary>바이트를 그대로 쓴다(길이는 기록하지 않는다).</summary>
    public bool WriteBytes(ReadOnlySpan<byte> value)
    {
        if (!TryReserve(value.Length, out Span<byte> s)) return false;
        value.CopyTo(s);
        return true;
    }

    /// <summary>[바이트 수:ushort][UTF-8]. null 은 빈 문자열로 쓴다. 65535바이트를 넘거나, 짝 없는 서로게이트가 있거나, 공간이 모자라면 false.</summary>
    public bool WriteString(ReadOnlySpan<char> value)
    {
        if (_failed) return false;
        int bytes;
        try { bytes = SpanReader.StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException) { _failed = true; return false; }

        if (bytes > ushort.MaxValue || bytes > Remaining - 2)
        {
            _failed = true;
            return false;
        }
        WriteUInt16((ushort)bytes);
        SpanReader.StrictUtf8.GetBytes(value, _buf.Slice(_pos, bytes));
        _pos += bytes;
        return true;
    }
}
