using System;
using System.Buffers.Binary;

namespace Core.Util;

public static class ClientDataHandshake
{
    /// <summary>기본 패킷 번호. 다른 번호 체계를 쓰면 각 메서드의 requestId/responseId 로 넘긴다.</summary>
    public const ushort Request = 30, Response = 31;
    public const byte Accepted = 0, UpdateRequired = 1, NotRequired = 2;
    public static bool IsVersion(string? value)
    {
        if (value == null || value.Length != 64) return false;
        foreach (char c in value) if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
        return true;
    }
    public static byte[] BuildRequest(string version, ushort requestId = Request)
    {
        if (!IsVersion(version)) throw new ArgumentException("Invalid data version");
        byte[] p = new byte[36];
        BinaryPrimitives.WriteUInt16LittleEndian(p, 36);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), requestId);
        Convert.FromHexString(version).CopyTo(p, 4);
        return p;
    }
    public static bool TryReadRequest(ReadOnlySpan<byte> p, out string version, ushort requestId = Request)
    {
        version = "";
        if (p.Length != 36 || BinaryPrimitives.ReadUInt16LittleEndian(p) != 36 || BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(2)) != requestId) return false;
        version = Convert.ToHexString(p.Slice(4)).ToLowerInvariant(); return true;
    }
    public static byte[] BuildResponse(byte result, ushort responseId = Response) => new byte[] { 5, 0, (byte)responseId, (byte)(responseId >> 8), result };
    public static bool TryReadResponse(ReadOnlySpan<byte> p, out byte result, ushort responseId = Response)
    {
        result = 255;
        if (p.Length != 5 || p[0] != 5 || p[1] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(2)) != responseId || p[4] > NotRequired) return false;
        result = p[4]; return true;
    }
}
