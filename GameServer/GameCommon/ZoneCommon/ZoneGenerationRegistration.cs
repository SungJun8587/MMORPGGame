using System;
using Game.Generated;

namespace Game.ZoneCommon;

// Server-only extension of registration; generated legacy packet remains unchanged.
public static class ZoneGenerationRegistration
{
    public const uint Version = 3;
    public const uint DataVersionProtocol = 4;
    public const int Size = ZoneRegisterReq.Size + 16;

    public static byte[] Build(ZoneRegisterReq request, Guid generation)
    {
        if (generation == Guid.Empty) throw new ArgumentException("Empty generation", nameof(generation));
        request.ProtocolVersion = Version;
        byte[] packet = new byte[Size];
        request.Write(packet.AsSpan(0, ZoneRegisterReq.Size));
        PacketIO.WriteHeader(packet, Size, (ushort)ZoneServerPacketType.ZoneRegisterReq);
        generation.TryWriteBytes(packet.AsSpan(ZoneRegisterReq.Size, 16));
        return packet;
    }

    public static byte[] Build(ZoneRegisterReq request, Guid generation, string dataVersion)
    {
        byte[] hash = Convert.FromHexString(dataVersion);
        if (hash.Length != 32) throw new ArgumentException("Invalid data version");
        byte[] packet = new byte[Size + 32];
        Build(request, generation).CopyTo(packet, 0);
        request.ProtocolVersion = DataVersionProtocol;
        request.Write(packet.AsSpan(0, ZoneRegisterReq.Size));
        PacketIO.WriteHeader(packet, packet.Length, (ushort)ZoneServerPacketType.ZoneRegisterReq);
        hash.CopyTo(packet, Size);
        return packet;
    }

    public static bool TryRead(ReadOnlySpan<byte> packet, out ZoneRegisterReq request, out Guid generation)
        => TryRead(packet, out request, out generation, out _);

    public static bool TryRead(ReadOnlySpan<byte> packet, out ZoneRegisterReq request, out Guid generation, out string? dataVersion)
    {
        dataVersion = null;
        generation = Guid.Empty;
        request = default;
        if (!PacketIO.HasValidHeader(packet, (ushort)ZoneServerPacketType.ZoneRegisterReq) ||
            !ZoneRegisterReq.TryRead(packet, out request)) return false;
        if (request.ProtocolVersion == DataVersionProtocol)
        {
            if (packet.Length != Size + 32) return false;
            generation = new Guid(packet.Slice(ZoneRegisterReq.Size, 16));
            dataVersion = Convert.ToHexString(packet.Slice(Size, 32)).ToLowerInvariant();
            return generation != Guid.Empty;
        }
        if (request.ProtocolVersion == Version)
        {
            if (packet.Length != Size) return false;
            generation = new Guid(packet.Slice(ZoneRegisterReq.Size, 16));
            return generation != Guid.Empty;
        }
        // Legacy and unknown versions retain the old registration response path.
        return packet.Length == ZoneRegisterReq.Size;
    }
}
