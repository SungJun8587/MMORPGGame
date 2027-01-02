using Core.EventLog;

namespace Game.LogServer;

// Only hard-coded SQL identifiers are used. All event data is parameterized.
internal sealed record EconomySqlRow(string Table, (string Column, object? Value)[] Details);
internal static class EconomySql
{
    public static EconomySqlRow Project(EconomyChange change)
    {
        return change switch
        {
            CurrencyMovement c => new(c.CurrencyType switch {
                CurrencyType.Gold => "gold_logs", CurrencyType.RedDiamond => "red_diamond_logs",
                CurrencyType.BlueDiamond => "blue_diamond_logs", _ => throw new InvalidDataException("Currency route.")
            }, [
                ("currency_type",(byte)c.CurrencyType),("operation",(byte)c.Operation),("flow_type",(byte)c.Flow),
                ("reason",(ushort)c.Reason),("delta",c.Delta),("balance_before",c.BalanceBefore),("balance_after",c.BalanceAfter)
            ]),
            EquipmentMovement m => new("equipment_logs", [
                ("equipment_instance_id",m.EquipmentInstanceId),("item_id",m.ItemId),("operation",(byte)m.Operation),
                ("flow_type",(byte)m.Flow),("reason",(ushort)m.Reason),("counterparty_character_id",m.CounterpartyCharacterId),
                ("enhance_level",m.Snapshot.EnhanceLevel),("grade_id",m.Snapshot.GradeId)
            ]),
            ItemMovement i => new("item_logs", [
                ("item_id",i.ItemId),("item_instance_id",i.ItemInstanceId),("operation",(byte)i.Operation),
                ("flow_type",(byte)i.Flow),("reason",(ushort)i.Reason),("delta",i.Delta),
                ("quantity_before",i.QuantityBefore),("quantity_after",i.QuantityAfter),("counterparty_character_id",i.CounterpartyCharacterId)
            ]),
            EquipmentEnhancement h => new("equipment_enhance_logs", [
                ("equipment_instance_id",h.EquipmentInstanceId),("item_id",h.ItemId),("enhance_before",h.EnhanceBefore),
                ("enhance_after",h.EnhanceAfter),("outcome",(byte)h.Outcome),("failure_action",(byte)h.FailureAction)
            ]),
            EquipmentUpgrade u => new("equipment_upgrade_logs", [
                ("equipment_instance_id",u.EquipmentInstanceId),("item_id",u.ItemId),("item_id_after",u.ItemIdAfter),
                ("grade_before",u.GradeBefore),("grade_after",u.GradeAfter),("operation",(byte)u.Operation)
            ]),
            EquipmentOptionChange o => new("equipment_option_logs", [
                ("equipment_instance_id",o.EquipmentInstanceId),("item_id",o.ItemId),("operation",(byte)o.Operation),
                ("before_count",o.Before.Length),("after_count",o.After.Length)
            ]),
            EquipmentSocketChange s => new("equipment_socket_logs", [
                ("equipment_instance_id",s.EquipmentInstanceId),("item_id",s.ItemId),("operation",(byte)s.Operation),
                ("before_count",s.Before.Length),("after_count",s.After.Length)
            ]),
            EquipmentStateChange s => new("equipment_state_logs", [
                ("equipment_instance_id",s.EquipmentInstanceId),("item_id",s.ItemId),("operation",(byte)s.Operation),
                ("before_flag",s.BeforeFlag),("after_flag",s.AfterFlag),("before_durability",s.BeforeDurability),
                ("after_durability",s.AfterDurability),("before_expires_utc",s.BeforeExpiresUtc?.UtcDateTime),
                ("after_expires_utc",s.AfterExpiresUtc?.UtcDateTime)
            ]),
            _ => throw new InvalidDataException("Unknown economy route.")
        };
    }
}
