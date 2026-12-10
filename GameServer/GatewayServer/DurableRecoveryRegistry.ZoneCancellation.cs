using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal sealed partial class DurableRecoveryRegistry
{
    // Historical evidence only, never authorizes restart release by itself.
    internal async Task<bool> RecordCancelledRemovalAsync(ProducerIdentity producer, RecoveryIdentity identity, CancellationToken ct)
    {
        if (!identity.IsValid || identity.Kind != RecoveryKind.ZoneReservation || identity.OwnerId != identity.RecoveryId ||
            producer.ServerId != identity.ServerId || producer.InstanceEpoch != identity.InstanceEpoch ||
            producer.InstanceId != identity.InstanceId) return false;
        producer.Validate();
#if USE_MYSQL
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@server", identity.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", identity.InstanceEpoch);
        cmd.Parameters.AddWithValue("@instance", identity.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@id", identity.RecoveryId.ToString("N"));
        cmd.Parameters.AddWithValue("@char", identity.SubjectId);
        cmd.Parameters.AddWithValue("@world", identity.WorldId);
        cmd.Parameters.AddWithValue("@zone", identity.ZoneId);
        cmd.Parameters.AddWithValue("@generation", identity.ZoneGeneration.ToString("N"));
        cmd.Parameters.AddWithValue("@ownership", identity.OwnershipEpoch);
        cmd.Parameters.AddWithValue("@transfer", identity.TransferId.ToString("N"));
        cmd.Parameters.AddWithValue("@revision", 0UL);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != identity.InstanceEpoch) return false;
        const string exact = @" recovery_id=@id AND owner_id=@id AND server_id=@server AND instance_epoch=@epoch
            AND instance_id=@instance AND kind=2 AND subject_id=@char AND world_id=@world AND zone_id=@zone
            AND zone_generation=@generation AND ownership_epoch=@ownership AND transfer_id=@transfer AND recovery_phase IN (0,2)";
        cmd.CommandText = "SELECT recovery_id FROM gateway_recovery WHERE" + exact + " FOR UPDATE";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) return false;
        cmd.CommandText = @"SELECT COUNT(*) FROM player_ownership o JOIN player_save_version v ON v.char_id=o.char_id
            WHERE o.char_id=@char AND o.ownership_epoch=@ownership AND o.transfer_id=@transfer AND o.phase=0
            AND v.ownership_epoch=@ownership AND v.save_revision=0
            AND NOT EXISTS (SELECT 1 FROM player_final_save_receipt f WHERE f.char_id=@char AND f.ownership_epoch=@ownership AND f.transfer_id=@transfer)";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        cmd.CommandText = "UPDATE gateway_recovery SET recovery_phase=2, completed_utc=UTC_TIMESTAMP(6), zone_cancel_revision=@revision, zone_cancelled_utc=UTC_TIMESTAMP(6) WHERE" + exact + " AND recovery_phase=0 AND completed_utc IS NULL AND zone_cancel_revision IS NULL AND zone_cancelled_utc IS NULL AND zone_final_revision IS NULL AND zone_removed_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        cmd.CommandText = "SELECT COUNT(*) FROM gateway_recovery WHERE" + exact + " AND recovery_phase=2 AND completed_utc IS NOT NULL AND zone_cancel_revision=@revision AND zone_cancelled_utc IS NOT NULL AND zone_final_revision IS NULL AND zone_removed_utc IS NULL";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
