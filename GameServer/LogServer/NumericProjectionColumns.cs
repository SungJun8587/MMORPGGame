namespace Game.LogServer;

internal static class NumericProjectionColumns
{
    internal static readonly IReadOnlyDictionary<string,string[]> Details = new Dictionary<string,string[]>
    {
        ["gold_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,currency_type,operation,flow_type,reason,delta,balance_before,balance_after".Split(','),
        ["red_diamond_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,currency_type,operation,flow_type,reason,delta,balance_before,balance_after".Split(','),
        ["blue_diamond_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,currency_type,operation,flow_type,reason,delta,balance_before,balance_after".Split(','),
        ["equipment_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,operation,flow_type,reason,counterparty_character_id,enhance_level,grade_id".Split(','),
        ["equipment_enhance_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,enhance_before,enhance_after,outcome,failure_action".Split(','),
        ["equipment_upgrade_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,item_id_after,grade_before,grade_after,operation".Split(','),
        ["equipment_option_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,operation,before_count,after_count".Split(','),
        ["equipment_socket_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,operation,before_count,after_count".Split(','),
        ["equipment_state_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,equipment_instance_id,item_id,operation,before_flag,after_flag,before_durability,after_durability,before_expires_utc,after_expires_utc".Split(','),
        ["item_logs"] = "transaction_id,occurred_utc,account_id,character_id,group_id,channel_id,zone_id,server_role,category,event_kind,result,asset_version,reference_id,item_id,item_instance_id,operation,flow_type,reason,delta,quantity_before,quantity_after,counterparty_character_id".Split(','),
    };
}
