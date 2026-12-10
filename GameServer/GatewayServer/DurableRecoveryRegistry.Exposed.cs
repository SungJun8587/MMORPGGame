using System;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal sealed partial class DurableRecoveryRegistry
{
    // Even requireAttempts cannot prove legacy writers recorded every attempt. Diagnostic only.
    // Historical coverage is not per-attempt coverage. Never use this result to release an account.
    internal async Task<bool> HasCompletedLinkedZoneHistoryAsync(RecoveryIdentity account, CancellationToken ct, bool requireAttempts = false)
    {
        if (!account.IsValid || account.Kind != RecoveryKind.AccountRelease || account.OwnerId != account.RecoveryId) return false;
#if USE_MYSQL
        await using var db = new MySqlConnection(_connectionString);
        await db.OpenAsync(ct).ConfigureAwait(false);
        return await CheckLinkedHistoryAsync(db, null, account, ct, requireAttempts).ConfigureAwait(false);
#else
        await Task.CompletedTask;
        return false;
#endif
    }
#if USE_MYSQL
    private static async Task<bool> CheckLinkedHistoryAsync(MySqlConnection db, MySqlTransaction? tx, RecoveryIdentity account, CancellationToken ct, bool requireAttempts)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@id", account.RecoveryId.ToString("N"));
        cmd.Parameters.AddWithValue("@account", account.SubjectId);
        cmd.Parameters.AddWithValue("@server", account.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", account.InstanceEpoch);
        cmd.Parameters.AddWithValue("@instance", account.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@world", account.WorldId);
        cmd.CommandText = @"SELECT COUNT(*) FROM gateway_recovery a
WHERE a.recovery_id=@id AND a.owner_id=@id AND a.kind=1 AND a.subject_id=@account
AND a.server_id=@server AND a.instance_epoch=@epoch AND a.instance_id=@instance AND a.world_id=@world
AND a.recovery_phase=0 AND a.account_exposure=1 AND a.redis_lease_token IS NOT NULL
AND EXISTS (SELECT 1 FROM world_account_session s WHERE s.account_id=@account AND s.owner_id=@id)
AND EXISTS (SELECT 1 FROM gateway_account_character_intent c WHERE c.account_recovery_id=@id)

AND NOT EXISTS (SELECT 1 FROM gateway_zone_account_owner l WHERE l.account_recovery_id=@id
 AND NOT EXISTS (SELECT 1 FROM gateway_recovery z
 JOIN gateway_zone_account_intent za ON za.zone_recovery_id=z.recovery_id AND za.account_id=@account
 JOIN gateway_account_character_intent c ON c.account_recovery_id=@id AND c.char_id=z.subject_id
 WHERE z.recovery_id=l.zone_recovery_id AND z.owner_id=z.recovery_id AND z.kind=2
 AND z.server_id=@server AND z.instance_epoch=@epoch AND z.instance_id=@instance AND z.world_id=@world
 AND z.recovery_phase=2 AND z.completed_utc IS NOT NULL
 AND ((z.zone_final_revision>0 AND z.zone_removed_utc IS NOT NULL AND z.zone_cancel_revision IS NULL AND z.zone_cancelled_utc IS NULL
 AND EXISTS (SELECT 1 FROM player_final_save_receipt f WHERE f.char_id=z.subject_id AND f.ownership_epoch=z.ownership_epoch
 AND f.transfer_id=z.transfer_id AND f.save_revision=z.zone_final_revision AND f.hash_version=1))
 OR (z.zone_cancel_revision=0 AND z.zone_cancelled_utc IS NOT NULL AND z.zone_final_revision IS NULL AND z.zone_removed_utc IS NULL
 AND NOT EXISTS (SELECT 1 FROM player_final_save_receipt f WHERE f.char_id=z.subject_id AND f.ownership_epoch=z.ownership_epoch AND f.transfer_id=z.transfer_id)))))
AND NOT EXISTS (SELECT 1 FROM gateway_zone_account_intent za JOIN gateway_recovery z ON z.recovery_id=za.zone_recovery_id
 WHERE za.account_id=@account AND z.server_id=@server AND z.instance_epoch=@epoch AND z.instance_id=@instance AND z.world_id=@world
 AND NOT EXISTS (SELECT 1 FROM gateway_zone_account_owner l WHERE l.zone_recovery_id=z.recovery_id))";
        if (!requireAttempts)
            cmd.CommandText += @"
AND NOT EXISTS (SELECT 1 FROM gateway_account_character_intent c WHERE c.account_recovery_id=@id
 AND NOT EXISTS (SELECT 1 FROM gateway_zone_account_owner l JOIN gateway_recovery z ON z.recovery_id=l.zone_recovery_id
 WHERE l.account_recovery_id=@id AND z.subject_id=c.char_id))";
        if (requireAttempts)
        {
            // Evaluate coverage in the same SQL statement/snapshot as removal proofs.
            cmd.CommandText += @"
AND EXISTS (SELECT 1 FROM gateway_entry_attempt e WHERE e.account_recovery_id=@id)
AND NOT EXISTS (SELECT 1 FROM gateway_account_character_intent c WHERE c.account_recovery_id=@id
 AND NOT EXISTS (SELECT 1 FROM gateway_entry_attempt e WHERE e.account_recovery_id=@id AND e.char_id=c.char_id))
AND NOT EXISTS (SELECT 1 FROM gateway_entry_attempt e WHERE e.account_recovery_id=@id
 AND (NOT EXISTS (SELECT 1 FROM gateway_account_character_intent c WHERE c.account_recovery_id=@id AND c.char_id=e.char_id)
 OR NOT ((e.dispatch_state <=> 2 AND e.zone_recovery_id IS NULL)
 OR (e.dispatch_state <=> 1 AND EXISTS (SELECT 1 FROM gateway_zone_account_owner l JOIN gateway_recovery z ON z.recovery_id=l.zone_recovery_id
 WHERE l.account_recovery_id=@id AND l.zone_recovery_id=e.zone_recovery_id AND z.subject_id=e.char_id)))))
AND NOT EXISTS (SELECT 1 FROM gateway_zone_account_owner l WHERE l.account_recovery_id=@id
 AND NOT EXISTS (SELECT 1 FROM gateway_entry_attempt e WHERE e.account_recovery_id=@id AND e.zone_recovery_id=l.zone_recovery_id AND e.dispatch_state=1))";
        }
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 1;
    }
#endif
}
