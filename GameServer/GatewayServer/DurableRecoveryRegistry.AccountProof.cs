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
    // Live worker only. complete requires verified Redis release (or explicit SQL-only mode).
    internal async Task<bool> UpdateAccountProofAsync(ProducerIdentity producer, RecoveryIdentity identity,
        string token, bool complete, CancellationToken ct)
    {
        producer.Validate();
        if (!identity.IsValid || identity.Kind != RecoveryKind.AccountRelease || identity.RecoveryId != identity.OwnerId ||
            producer.ServerId != identity.ServerId || producer.InstanceEpoch != identity.InstanceEpoch ||
            producer.InstanceId != identity.InstanceId || token == null ||
            (token.Length != 0 && (!Guid.TryParseExact(token, "N", out var parsed) || parsed == Guid.Empty))) return false;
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
        cmd.Parameters.AddWithValue("@token", token);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != identity.InstanceEpoch) return false;
        if (!await VerifyDiagnosticScopeAsync(cmd, identity, ct).ConfigureAwait(false)) return false;
        if (_diagnosticScope != null && token.Length == 0) return false;
        string exact = @" WHERE recovery_id=@id AND server_id=@server AND instance_epoch=@epoch AND instance_id=@instance
            AND kind=1 AND subject_id=@account AND owner_id=@owner AND world_id=@world AND zone_id=0
            AND zone_generation='00000000000000000000000000000000' AND ownership_epoch=0 AND transfer_id='00000000000000000000000000000000'";
        if (_diagnosticScope != null)
            exact += " AND account_exposure=0 AND redis_lease_token IS NOT NULL AND redis_lease_token<>''";
        cmd.CommandText = "SELECT recovery_phase FROM gateway_recovery" + exact + " FOR UPDATE";
        var phase = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (phase == null || phase == DBNull.Value) return false;
        int state = Convert.ToInt32(phase);
        if (state < 0 || state > 2) return false;
        if (!complete && state == 0)
        {
            cmd.CommandText = "UPDATE gateway_recovery SET redis_lease_token=@token" + exact + " AND redis_lease_token IS NULL AND recovery_phase=0";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        cmd.CommandText = "SELECT COUNT(*) FROM gateway_recovery" + exact + " AND redis_lease_token=@token";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        if (complete)
        {
            if (state == 0) return false;
            cmd.CommandText = "SELECT COUNT(*) FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return false;
            if (state == 1)
            {
                cmd.CommandText = "UPDATE gateway_recovery SET recovery_phase=2, completed_utc=UTC_TIMESTAMP(6)" + exact + " AND recovery_phase=1 AND redis_lease_token=@token";
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
