using System.Text.Json.Serialization;

namespace Core.EventLog;

// The discriminator is a fixed wire contract, not caller-supplied arbitrary text.
// The payload has one concrete type; separate records cannot accidentally mix categories.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "Type")]
[JsonDerivedType(typeof(CurrencyMovement), "Currency")]
[JsonDerivedType(typeof(EquipmentMovement), "Equipment")]
[JsonDerivedType(typeof(ItemMovement), "Item")]
[JsonDerivedType(typeof(EquipmentEnhancement), "Enhance")]
[JsonDerivedType(typeof(EquipmentUpgrade), "Upgrade")]
[JsonDerivedType(typeof(EquipmentOptionChange), "Option")]
[JsonDerivedType(typeof(EquipmentSocketChange), "Socket")]
[JsonDerivedType(typeof(EquipmentStateChange), "State")]
public abstract record EconomyChange([property: JsonRequired] Guid TransactionId, [property: JsonRequired] long Version, long? ReferenceId)
{
    internal void ValidateCommon()
    {
        if (TransactionId == Guid.Empty || Version <= 0 || ReferenceId is <= 0)
            throw new ArgumentException("Invalid economic transaction identity.");
    }
    internal static void Defined<T>(T value, bool allowZero = false) where T : struct, Enum
    {
        if (!Enum.IsDefined(value) || (!allowZero && Convert.ToInt64(value) == 0))
            throw new ArgumentException("Invalid economic enum.");
    }
    internal static void Movement(AssetOperation operation, AssetFlowType flow, long delta, long before, long after)
    {
        Defined(operation); Defined(flow);
        if (delta == 0 || before < 0 || after < 0 || checked(before + delta) != after ||
            (operation == AssetOperation.Gain) != (delta > 0) ||
            ((flow is AssetFlowType.Create or AssetFlowType.TransferIn) && delta < 0) ||
            ((flow is AssetFlowType.Destroy or AssetFlowType.TransferOut) && delta > 0))
            throw new ArgumentException("Invalid asset movement.");
    }
    internal static void EquipmentId(long instanceId, uint itemId)
    {
        if (instanceId <= 0 || itemId == 0) throw new ArgumentException("Invalid equipment identity.");
    }
}
public sealed record CurrencyMovement(Guid TransactionId, long Version, CurrencyType CurrencyType,
    AssetOperation Operation, AssetFlowType Flow, [property: JsonRequired] CurrencyReason Reason, [property: JsonRequired] long Delta, [property: JsonRequired] long BalanceBefore, [property: JsonRequired] long BalanceAfter,
    long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record ItemMovement(Guid TransactionId, long Version, uint ItemId, AssetOperation Operation,
    AssetFlowType Flow, ItemReason Reason, [property: JsonRequired] long Delta, [property: JsonRequired] long QuantityBefore, [property: JsonRequired] long QuantityAfter,
    long? ItemInstanceId = null, long? CounterpartyCharacterId = null, long? ReferenceId = null)
    : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentOptionValue(uint OptionId, [property: JsonRequired] long Value, [property: JsonRequired] bool Locked);
public sealed record EquipmentSocketValue([property: JsonRequired] int Slot, [property: JsonRequired] uint GemItemId);
public sealed record EquipmentSnapshot([property: JsonRequired] int EnhanceLevel, int GradeId, [property: JsonRequired] int Durability, [property: JsonRequired] bool Bound, [property: JsonRequired] bool Locked, [property: JsonRequired] bool Equipped,
    EquipmentOptionValue[] Options, EquipmentSocketValue[] Sockets, DateTimeOffset? ExpiresUtc = null);

public sealed record EquipmentMovement(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    AssetOperation Operation, AssetFlowType Flow, EquipmentReason Reason, EquipmentSnapshot Snapshot,
    long? CounterpartyCharacterId = null, long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentEnhancement(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    [property: JsonRequired] int EnhanceBefore, [property: JsonRequired] int EnhanceAfter, EquipmentEnhanceOutcome Outcome, [property: JsonRequired] EnhanceFailureAction FailureAction,
    long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentUpgrade(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    uint ItemIdAfter, int GradeBefore, int GradeAfter, EquipmentUpgradeOperation Operation,
    long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentOptionChange(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    EquipmentOptionOperation Operation, EquipmentOptionValue[] Before, EquipmentOptionValue[] After,
    long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentSocketChange(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    EquipmentSocketOperation Operation, EquipmentSocketValue[] Before, EquipmentSocketValue[] After,
    long? ReferenceId = null) : EconomyChange(TransactionId, Version, ReferenceId);

public sealed record EquipmentStateChange(Guid TransactionId, long Version, long EquipmentInstanceId, uint ItemId,
    EquipmentStateOperation Operation, bool? BeforeFlag = null, bool? AfterFlag = null,
    int? BeforeDurability = null, int? AfterDurability = null,
    DateTimeOffset? BeforeExpiresUtc = null, DateTimeOffset? AfterExpiresUtc = null, long? ReferenceId = null)
    : EconomyChange(TransactionId, Version, ReferenceId);
