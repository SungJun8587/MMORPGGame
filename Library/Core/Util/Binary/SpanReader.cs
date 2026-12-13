// SpanReader.cs : 바이트 버퍼를 경계를 검사하며 차례로 읽기.
using System;
using System.Buffers.Binary;
using System.Text;

namespace Core.Util;

/// <summary>
/// <see cref="SpanWriter"/>로 쓴 버퍼(또는 C++ CBufferWriter 가 만든 리틀 엔디안 데이터)를 앞에서부터 읽는다.
/// 데이터가 모자라거나 형식이 틀리면 예외 없이 false 와 기본값을 돌려주며, 한 번 실패하면 이후 읽기도 모두 실패한다.
/// 받은 패킷처럼 믿을 수 없는 입력은 읽은 뒤 <see cref="Failed"/>와 <see cref="Remaining"/>을 확인한다. ref struct 이므로 다른 메서드에는 ref 로 넘긴다.
/// </summary>
public ref struct SpanReader
{
    // 잘못된 바이트를 대체 문자로 바꾸지 않고 실패로 처리한다.
    internal static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ReadOnlySpan<byte> _buf;
    private int _pos;
    private bool _failed;

    public SpanReader(ReadOnlySpan<byte> buffer)
    {
        _buf = buffer;
        _pos = 0;
        _failed = false;
    }

    /// <summary>지금까지 읽은 바이트 수.</summary>
    public readonly int Position => _pos;
    public readonly int Remaining => _buf.Length - _pos;
    public readonly bool Failed => _failed;

    /// <summary>length 바이트를 복사 없이 원본 버퍼의 조각으로 돌려준다(원본이 살아 있는 동안만 유효).</summary>
    public bool TryReadBytes(int length, out ReadOnlySpan<byte> value)
    {
        if (_failed || (uint)length > (uint)Remaining)
        {
            _failed = true;
            value = default;
            return false;
        }
        value = _buf.Slice(_pos, length);
        _pos += length;
        return true;
    }

    public bool Skip(int length) => TryReadBytes(length, out _);

    public bool ReadByte(out byte value)
    {
        bool ok = TryReadBytes(1, out ReadOnlySpan<byte> s);
        value = ok ? s[0] : default;
        return ok;
    }

    public bool ReadSByte(out sbyte value)
    {
        bool ok = ReadByte(out byte b);
        value = unchecked((sbyte)b);
        return ok;
    }

    /// <summary>0 이 아니면 true 로 읽는다.</summary>
    public bool ReadBool(out bool value)
    {
        bool ok = ReadByte(out byte b);
        value = b != 0;
        return ok;
    }

    public bool ReadInt16(out short value)
    {
        bool ok = TryReadBytes(2, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadInt16LittleEndian(s) : default;
        return ok;
    }

    public bool ReadUInt16(out ushort value)
    {
        bool ok = TryReadBytes(2, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadUInt16LittleEndian(s) : default;
        return ok;
    }

    public bool ReadInt32(out int value)
    {
        bool ok = TryReadBytes(4, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadInt32LittleEndian(s) : default;
        return ok;
    }

    public bool ReadUInt32(out uint value)
    {
        bool ok = TryReadBytes(4, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadUInt32LittleEndian(s) : default;
        return ok;
    }

    public bool ReadInt64(out long value)
    {
        bool ok = TryReadBytes(8, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadInt64LittleEndian(s) : default;
        return ok;
    }

    public bool ReadUInt64(out ulong value)
    {
        bool ok = TryReadBytes(8, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadUInt64LittleEndian(s) : default;
        return ok;
    }

    public bool ReadSingle(out float value)
    {
        bool ok = TryReadBytes(4, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadSingleLittleEndian(s) : default;
        return ok;
    }

    public bool ReadDouble(out double value)
    {
        bool ok = TryReadBytes(8, out ReadOnlySpan<byte> s);
        value = ok ? BinaryPrimitives.ReadDoubleLittleEndian(s) : default;
        return ok;
    }

    /// <summary>[바이트 수:ushort][UTF-8]. 바이트 수가 maxBytes 를 넘거나, 데이터가 모자라거나, UTF-8 이 아니면 false.</summary>
    public bool ReadString(out string value, int maxBytes = ushort.MaxValue)
    {
        value = string.Empty;
        if (!ReadUInt16(out ushort bytes))
            return false;
        if (bytes > maxBytes)
        {
            _failed = true;
            return false;
        }
        if (!TryReadBytes(bytes, out ReadOnlySpan<byte> s))
            return false;
        try { value = StrictUtf8.GetString(s); }
        catch (DecoderFallbackException)
        {
            _failed = true;
            return false;
        }
        return true;
    }
}
