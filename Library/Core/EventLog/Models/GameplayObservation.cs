using System.Text.Json.Serialization;

namespace Core.EventLog;

// Version 3 runtime evidence. Never a committed balance transaction; do not
// project these observations into the authoritative economy tables.
public enum GameplayActionReason : ushort
{
    Unknown = 0, MonsterReward = 100, GroundPickup = 101, QuestReward = 102,
    AttendanceReward = 103, GrowthReward = 104, MailClaim = 105,
    ShopPurchase = 200, PackagePurchase = 201, PackageClaim = 202,
    SkillPurchase = 203, PetPurchase = 204, BagExpand = 205,
    ItemUse = 300, TeleportItem = 301, EquipmentEnhance = 310,
    EquipmentUpgrade = 320, EquipmentWear = 330, AccessoryWear = 331,
    AdminCurrency = 700, AdminItem = 701, AdminEquipmentGrant = 702, AdminEquipmentWear = 703
}
public enum GameplayAssetKind : byte { Currency = 1, Item = 2 }
public enum GameplayEquipmentField : byte
{
    OwnedMask = 1, WornTier = 2, AccessoryOwnedMask = 3,
    AccessoryKind = 4, AccessoryTier = 5, EnhanceLevel = 6, EnhanceFailStreak = 7
}
public enum GameplayOutcome : byte { Observed = 1, EnhanceSucceeded = 2, EnhanceFailed = 3 }

public sealed record GameplayAssetDelta(
    [property: JsonRequired] GameplayAssetKind Kind, [property: JsonRequired] uint Id,
    [property: JsonRequired] uint Before, [property: JsonRequired] uint After)
{
    [JsonIgnore] public long Delta => (long)After - Before;
}
public sealed record GameplayEquipmentDelta(
    [property: JsonRequired] GameplayEquipmentField Field, [property: JsonRequired] int Index,
    [property: JsonRequired] byte Before, [property: JsonRequired] byte After);

public sealed record GameplayObservation(
    [property: JsonRequired] GameplayActionReason Reason,
    [property: JsonRequired] GameplayOutcome Outcome,
    [property: JsonRequired] ulong OwnershipEpoch,
    [property: JsonRequired] ulong MutationRevisionBefore,
    [property: JsonRequired] ulong MutationRevisionAfter,
    [property: JsonRequired] ulong SaveRevisionBefore,
    [property: JsonRequired] ulong SaveRevisionAfter,
    ulong? ReferenceId,
    [property: JsonRequired] GameplayAssetDelta[] Assets,
    [property: JsonRequired] GameplayEquipmentDelta[] Equipment)
{
    public void Validate(ServiceEvent e)
    {
        if (e.Kind != EventKind.GameplayObserved || e.Result != EventResult.Normal ||
            e.CharacterId is null || e.Currency is not null || e.Economy is not null ||
            e.AuthMethod is not null || e.CorrelationId is null || e.TransportSessionId is null ||
            Reason == GameplayActionReason.Unknown || !Enum.IsDefined(Reason) ||
            !Enum.IsDefined(Outcome) ||
            (Outcome != GameplayOutcome.Observed && Reason != GameplayActionReason.EquipmentEnhance) ||
            OwnershipEpoch == 0 || MutationRevisionAfter < MutationRevisionBefore ||
            SaveRevisionAfter < SaveRevisionBefore ||
            Assets is null || Equipment is null || Assets.Length > 1024 || Equipment.Length > 64 ||
            (Assets.Length == 0 && Equipment.Length == 0))
            throw new ArgumentException("Invalid gameplay observation.");
        var assets = new HashSet<(GameplayAssetKind, uint)>();
        foreach (var a in Assets)
            if (a is null || !Enum.IsDefined(a.Kind) || a.Id == 0 || a.Before == a.After || !assets.Add((a.Kind, a.Id)))
                throw new ArgumentException("Invalid observed asset.");
        var fields = new HashSet<(GameplayEquipmentField, int)>();
        foreach (var d in Equipment)
        {
            if (d is null || !Enum.IsDefined(d.Field) || d.Before == d.After || d.Index < 0 ||
                d.Index >= (d.Field switch {
                    GameplayEquipmentField.OwnedMask or GameplayEquipmentField.WornTier => 5,
                    GameplayEquipmentField.AccessoryOwnedMask or GameplayEquipmentField.EnhanceLevel or GameplayEquipmentField.EnhanceFailStreak => 6,
                    GameplayEquipmentField.AccessoryKind or GameplayEquipmentField.AccessoryTier => 1, _ => 0
                }) || !fields.Add((d.Field, d.Index)))
                throw new ArgumentException("Invalid observed equipment field.");
        }
    }
}
