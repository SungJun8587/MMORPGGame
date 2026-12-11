using System;
using System.Buffers.Binary;
using Game.Generated;

namespace Game.ZoneCommon;

public struct ZcMonsterProfileNotify : IPacket
{
    public const ushort Type = 2200;
    public const int Size = 14;
    public static int PacketSize => Size;
    public ulong EntityId;
    public byte Level;
    public byte Grade;

    public readonly int Write(Span<byte> p)
    {
        PacketIO.WriteHeader(p, Size, Type);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(4), EntityId);
        p[12] = Level;
        p[13] = Grade;
        return Size;
    }

    public static bool TryRead(ReadOnlySpan<byte> p, out ZcMonsterProfileNotify v)
    {
        v = default;
        if (p.Length != Size || !PacketIO.HasValidHeader(p, Type)) return false;
        v.EntityId = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(4));
        v.Level = p[12];
        v.Grade = p[13];
        return true;
    }
}

public struct ZcExtendedHeroStatsNotify : IPacket
{
    public const ushort Type = 2201;
    public const int Size = 36;
    public static int PacketSize => Size;
    public int AccuracyBonus;
    public int Evasion;
    public int CriticalChance;
    public int CriticalResistance;
    public int CriticalBonus;
    public int ArmorPenetration;
    public int DamageReduction;
    public int LevelPenaltyPerLevel;

    public readonly int Write(Span<byte> p)
    {
        PacketIO.WriteHeader(p, Size, Type);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(4), AccuracyBonus);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(8), Evasion);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(12), CriticalChance);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(16), CriticalResistance);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(20), CriticalBonus);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(24), ArmorPenetration);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(28), DamageReduction);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(32), LevelPenaltyPerLevel);
        return Size;
    }

    public static bool TryRead(ReadOnlySpan<byte> p, out ZcExtendedHeroStatsNotify v)
    {
        v = default;
        if (p.Length != Size || !PacketIO.HasValidHeader(p, Type)) return false;
        v.AccuracyBonus = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(4));
        v.Evasion = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(8));
        v.CriticalChance = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(12));
        v.CriticalResistance = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(16));
        v.CriticalBonus = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(20));
        v.ArmorPenetration = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(24));
        v.DamageReduction = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(28));
        v.LevelPenaltyPerLevel = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(32));
        return true;
    }
}

public struct ZcCombatOutcomeNotify : IPacket
{
    public const ushort Type = 2202;
    public const int Size = 21;
    public static int PacketSize => Size;
    public ulong AttackerId;
    public ulong VictimId;
    public byte Flags;

    public readonly int Write(Span<byte> p)
    {
        PacketIO.WriteHeader(p, Size, Type);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(4), AttackerId);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(12), VictimId);
        p[20] = Flags;
        return Size;
    }

    public static bool TryRead(ReadOnlySpan<byte> p, out ZcCombatOutcomeNotify v)
    {
        v = default;
        if (p.Length != Size || !PacketIO.HasValidHeader(p, Type)) return false;
        v.AttackerId = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(4));
        v.VictimId = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(12));
        v.Flags = p[20];
        return true;
    }
}


/// <summary>Atomic critical damage event. Damage is actual HP loss, not overkill.</summary>
public struct ZcCriticalDamageNotify : IPacket
{
    public const ushort Type = 2203;
    public const int Size = 36;
    public static int PacketSize => Size;
    public ulong AttackerId, TargetId;
    public int Damage, Hp, MaxHp, Absorbed;
    public readonly int Write(Span<byte> p)
    {
        PacketIO.WriteHeader(p, Size, Type);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(4), AttackerId);
        BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(12), TargetId);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(20), Damage);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(24), Hp);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(28), MaxHp);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(32), Absorbed);
        return Size;
    }
}
