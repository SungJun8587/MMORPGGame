internal static class HandoffSql
{
    // Read-only historical evidence. Current saved version prevents an old final receipt
    // from being accepted after a subsequent ownership epoch. No claims are changed.
    internal const string Query=@"SELECT COUNT(*)
FROM gateway_recovery z
JOIN gateway_recovery_producer_scope s ON s.server_id=z.server_id AND s.group_id=z.world_id
JOIN gateway_zone_account_owner link ON link.zone_recovery_id=z.recovery_id
JOIN gateway_recovery a ON a.recovery_id=link.account_recovery_id
  AND a.owner_id=a.recovery_id AND a.kind=1 AND a.world_id=z.world_id
  AND a.server_id=z.server_id AND a.instance_epoch=z.instance_epoch AND a.instance_id=z.instance_id
JOIN gateway_account_character_intent ci ON ci.account_recovery_id=a.recovery_id AND ci.char_id=z.subject_id
JOIN gateway_zone_account_intent zi ON zi.zone_recovery_id=z.recovery_id AND zi.account_id=a.subject_id
JOIN gateway_entry_attempt e ON e.zone_recovery_id=z.recovery_id AND e.account_recovery_id=a.recovery_id AND e.char_id=z.subject_id AND e.dispatch_state=1
JOIN characters c ON c.char_id=z.subject_id AND c.account_id=a.subject_id
JOIN players p ON p.char_id=c.char_id
JOIN player_ownership o ON o.char_id=c.char_id AND o.ownership_epoch=z.ownership_epoch AND o.transfer_id=z.transfer_id AND o.phase=0
JOIN player_save_version v ON v.char_id=c.char_id AND v.ownership_epoch=z.ownership_epoch AND v.save_revision=z.zone_final_revision
JOIN player_save_payload sp ON sp.char_id=c.char_id AND sp.ownership_epoch=v.ownership_epoch AND sp.save_revision=v.save_revision AND sp.hash_version=1
JOIN player_final_save_receipt f ON f.char_id=c.char_id AND f.ownership_epoch=v.ownership_epoch AND f.transfer_id=z.transfer_id AND f.save_revision=v.save_revision AND f.hash_version=1
JOIN player_final_receipt_producer fp ON fp.char_id=f.char_id AND fp.ownership_epoch=f.ownership_epoch AND fp.transfer_id=f.transfer_id AND fp.save_revision=f.save_revision
 AND fp.server_id=z.server_id AND fp.instance_epoch=z.instance_epoch AND fp.instance_id=z.instance_id
WHERE z.recovery_id=@reservation AND z.owner_id=z.recovery_id AND z.kind=2 AND z.subject_id=@char
  AND z.world_id=@group AND s.channel_id=@source AND s.gateway_id=@gateway
  AND z.ownership_epoch>0 AND z.zone_id>0 AND z.zone_session_id>0
  AND z.recovery_phase=2 AND z.completed_utc IS NOT NULL AND z.zone_removed_utc IS NOT NULL
  AND z.zone_final_revision>0 AND z.zone_cancel_revision IS NULL AND z.zone_cancelled_utc IS NULL
  AND a.subject_id=@account AND a.account_exposure=1 AND a.writer_coverage_version=1 AND a.recovery_phase=2
  AND a.sql_released_utc>=z.zone_removed_utc AND a.completed_utc>=a.sql_released_utc
  AND a.redis_lease_token IS NOT NULL AND CHAR_LENGTH(a.redis_lease_token)=32
  AND NOT EXISTS (SELECT 1 FROM world_account_session w WHERE w.account_id=@account)
  AND NOT EXISTS (SELECT 1 FROM player_journal_receipt j WHERE j.char_id=@char)
  AND NOT EXISTS (SELECT 1 FROM gateway_recovery other WHERE other.world_id=@group AND other.recovery_phase<>2
       AND ((other.kind=1 AND other.subject_id=@account) OR (other.kind=2 AND other.subject_id=@char)))";
}
