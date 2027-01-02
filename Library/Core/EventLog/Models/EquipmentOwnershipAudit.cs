using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Core.EventLog;

public enum EquipmentHoldingCategory : byte { Equipment = 1, Accessory = 2 }
public enum EquipmentHoldingOperation : byte { Baseline = 1, Acquired = 2, Retired = 3, WearChanged = 4 }

// Current game supports exactly one holding per category/slot/tier.
public readonly record struct EquipmentHolding(EquipmentHoldingCategory Category, byte Slot, byte Tier)
{
    public bool IsValid => Tier is >= 1 and <= 6 &&
        (Category == EquipmentHoldingCategory.Equipment ? Slot < 5 : Category == EquipmentHoldingCategory.Accessory && Slot < 6);

    public static Dictionary<EquipmentHolding, bool> Decode(byte[] owned, byte[] worn, byte[] accessories, byte kind, byte tier)
    {
        if (owned.Length != 5 || worn.Length != 5 || accessories.Length != 6 ||
            (tier != 0 && (kind >= 6 || tier > 6 || (accessories[kind] & (1 << tier)) == 0)))
            throw new ArgumentException("Invalid equipment snapshot.");
        var result = new Dictionary<EquipmentHolding, bool>();
        for (byte s = 0; s < 5; s++)
        {
            if ((owned[s] & ~0x7e) != 0 || worn[s] > 6 || (worn[s] != 0 && (owned[s] & (1 << worn[s])) == 0))
                throw new ArgumentException("Invalid owned/worn equipment.");
            for (byte t = 1; t <= 6; t++)
                if ((owned[s] & (1 << t)) != 0) result.Add(new(EquipmentHoldingCategory.Equipment,s,t),worn[s] == t);
        }
        for (byte s = 0; s < 6; s++)
        {
            if ((accessories[s] & ~0x7e) != 0) throw new ArgumentException("Invalid accessory mask.");
            for (byte t = 1; t <= 6; t++)
                if ((accessories[s] & (1 << t)) != 0) result.Add(new(EquipmentHoldingCategory.Accessory,s,t),kind == s && tier == t);
        }
        return result;
    }
}

// Deterministic for an exact versioned payload; legacy 0/0 saves cannot use it.
// Identity is not a replacement for the existing receipt/hash validation.
public static class SaveTransactionIdentity
{
    public static Guid Create(int group, ulong character, ulong epoch, ulong revision, ushort hashVersion, byte[] hash)
    {
        if (group <= 0 || character == 0 || epoch == 0 || revision == 0 || hashVersion == 0 || hash.Length != 32)
            throw new ArgumentException("Invalid versioned save identity.");
        // Domain-separated fixed-width encoding, independent of language/culture.
        Span<byte> bytes = stackalloc byte[8+4+8+8+8+2+32];
        "MMOEL14!"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32BigEndian(bytes[8..],group);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[12..],character);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[20..],epoch);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[28..],revision);
        BinaryPrimitives.WriteUInt16BigEndian(bytes[36..],hashVersion);
        hash.AsSpan().CopyTo(bytes[38..]);
        return new Guid(SHA256.HashData(bytes).AsSpan(0,16));
    }
}

// v4 is a committed holding lifecycle event, NOT a transferable item instance or
// a generic EquipmentMovement (the current game has no persistent item template ID).
public sealed record EquipmentOwnershipAudit(
    [property: JsonRequired] Guid TransactionId,
    [property: JsonRequired] long LedgerId,
    [property: JsonRequired] ulong OwnershipEpoch,
    [property: JsonRequired] ulong SaveRevision,
    [property: JsonRequired] long UnitId,
    [property: JsonRequired] EquipmentHoldingCategory HoldingCategory,
    [property: JsonRequired] byte Slot,
    [property: JsonRequired] byte Tier,
    [property: JsonRequired] EquipmentHoldingOperation Operation,
    [property: JsonRequired] bool? WasEquipped,
    [property: JsonRequired] bool? IsEquipped)
{
    public void Validate(ServiceEvent e)
    {
        if (e.Kind != EventKind.EquipmentOwnershipRecorded || e.Result != EventResult.Success ||
            e.AccountId is null || e.CharacterId is null || e.Currency != null || e.Economy != null ||
            e.Gameplay != null || e.AuthMethod != null || TransactionId == Guid.Empty || LedgerId <= 0 ||
            UnitId <= 0 || OwnershipEpoch == 0 || SaveRevision == 0 ||
            !(new EquipmentHolding(HoldingCategory,Slot,Tier).IsValid))
            throw new ArgumentException("Invalid holding audit identity.");
        bool valid = Operation switch
        {
            EquipmentHoldingOperation.Baseline or EquipmentHoldingOperation.Acquired => WasEquipped == null && IsEquipped.HasValue,
            EquipmentHoldingOperation.Retired => WasEquipped.HasValue && IsEquipped == null,
            EquipmentHoldingOperation.WearChanged => WasEquipped.HasValue && IsEquipped.HasValue && WasEquipped != IsEquipped,
            _ => false
        };
        if (!valid) throw new ArgumentException("Invalid holding lifecycle.");
    }
}
