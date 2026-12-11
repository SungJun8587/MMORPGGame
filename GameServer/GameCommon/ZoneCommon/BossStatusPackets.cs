using System;
using System.Buffers.Binary;
using Game.Generated;

namespace Game.ZoneCommon;

// Flags: 0 reset, 1 alive, 2 waiting, 3 dead without schedule.
public struct ZcBossStatusNotify : IPacket
{
    public const ushort Type = 2204;
    public static int PacketSize => 42;
    public uint ZoneId, MonsterId, Level;
    public ulong EntityId, RemainingMs;
    public byte Grade, Flags;
    public float X, Y;
    public readonly int Write(Span<byte> p)
    {
        PacketIO.WriteHeader(p, 42, Type);
        BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(4), ZoneId);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(8), EntityId);
        BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(16), MonsterId);
        BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(20), Level);
        p[24] = Grade; p[25] = Flags;
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(26), BitConverter.SingleToInt32Bits(X));
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(30), BitConverter.SingleToInt32Bits(Y));
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(34), RemainingMs);
        return 42;
    }
}
