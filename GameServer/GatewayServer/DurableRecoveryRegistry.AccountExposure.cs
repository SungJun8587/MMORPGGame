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
    // Monotonic possible-exposure marker, not evidence of actual Zone entry or final save.
    internal async Task<bool> MarkAccountExposureAsync(ProducerIdentity producer, RecoveryIdentity identity, ulong character, CancellationToken ct, Guid? entryAttemptId = null)
    {
        producer.Validate();
        if (entryAttemptId == Guid.Empty || character == 0 || !identity.IsValid || identity.Kind != RecoveryKind.AccountRelease || identity.RecoveryId != identity.OwnerId ||
            producer.ServerId != identity.ServerId || producer.InstanceEpoch != identity.InstanceEpoch ||
            producer.InstanceId != identity.InstanceId) return false;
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
        cmd.Parameters.AddWithValue("@account", identity.SubjectId);
        cmd.Parameters.AddWithValue("@owner", identity.OwnerId.ToString("N"));
        cmd.Parameters.AddWithValue("@world", identity.WorldId);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != identity.InstanceEpoch) return false;
        const string exact = @" WHERE recovery_id=@id AND server_id=@server AND instance_epoch=@epoch AND instance_id=@instance
            AND kind=1 AND subject_id=@account AND owner_id=@owner AND world_id=@world AND zone_id=0
            AND zone_generation='00000000000000000000000000000000' AND ownership_epoch=0 AND transfer_id='00000000000000000000000000000000'";
        cmd.CommandText = "SELECT account_exposure FROM gateway_recovery" + exact + " AND recovery_phase=0 AND redis_lease_token IS NOT NULL FOR UPDATE";
        var exposure = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (exposure == null || exposure == DBNull.Value) return false;
        int state = Convert.ToInt32(exposure);
        if (!entryAttemptId.HasValue)
        {
            cmd.CommandText = "SELECT COUNT(*) FROM gateway_recovery" + exact + " AND writer_coverage_version IS NOT NULL";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return false;
        }
        if (state != 0 && state != 1) return false;
        cmd.CommandText = "SELECT owner_id FROM world_account_session WHERE account_id=@account FOR UPDATE";
        var owner = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (owner is not string value || !string.Equals(value, identity.OwnerId.ToString("N"), StringComparison.Ordinal)) return false;
        if (state == 0)
        {
            cmd.CommandText = "UPDATE gateway_recovery SET account_exposure=1" + exact + " AND recovery_phase=0 AND account_exposure=0";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
        }
        cmd.Parameters.AddWithValue("@character", character);
        cmd.CommandText = @"INSERT INTO gateway_account_character_intent (account_recovery_id,char_id)
            VALUES (@id,@character) ON DUPLICATE KEY UPDATE char_id=char_id";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (entryAttemptId.HasValue)
        {
            cmd.Parameters.AddWithValue("@attempt", entryAttemptId.Value.ToString("N"));
            cmd.CommandText = @"INSERT INTO gateway_entry_attempt (attempt_id,account_recovery_id,char_id,dispatch_state)
                VALUES (@attempt,@id,@character,0) ON DUPLICATE KEY UPDATE attempt_id=attempt_id";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            cmd.CommandText = @"SELECT COUNT(*) FROM gateway_entry_attempt WHERE attempt_id=@attempt
                AND account_recovery_id=@id AND char_id=@character AND zone_recovery_id IS NULL AND dispatch_state=0";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
