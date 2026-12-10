using System;
using System.Buffers.Binary;

namespace Core.Util;

public static class ClientDataHandshake
{
    public const ushort Request = 30, Response = 31;
    public const byte Accepted = 0, UpdateRequired = 1, NotRequired = 2;
    public static bool IsVersion(string? value)
    {
        if (value == null || value.Length != 64) return false;
        foreach (char c in value) if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
        return true;
    }
    public static byte[] BuildRequest(string version)
    {
        if (!IsVersion(version)) throw new ArgumentException("Invalid data version");
        byte[] p = new byte[36];
        BinaryPrimitives.WriteUInt16LittleEndian(p, 36);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), Request);
        Convert.FromHexString(version).CopyTo(p, 4);
        return p;
    }
    public static bool TryReadRequest(ReadOnlySpan<byte> p, out string version)
    {
        version = "";
        if (p.Length != 36 || BinaryPrimitives.ReadUInt16LittleEndian(p) != 36 || BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(2)) != Request) return false;
        version = Convert.ToHexString(p.Slice(4)).ToLowerInvariant(); return true;
    }
    public static byte[] BuildResponse(byte result) => new byte[] { 5, 0, 31, 0, result };
    public static bool TryReadResponse(ReadOnlySpan<byte> p, out byte result)
    {
        result = 255;
        if (p.Length != 5 || p[0] != 5 || p[1] != 0 || p[2] != 31 || p[3] != 0 || p[4] > NotRequired) return false;
        result = p[4]; return true;
    }
}
