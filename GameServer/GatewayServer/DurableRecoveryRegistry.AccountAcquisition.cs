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
    internal async Task<bool> ClaimAccountWithEvidenceAsync(ProducerIdentity producer, RecoveryIdentity identity,
        string token, CancellationToken ct, bool trackedWriter = false)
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
        cmd.Parameters.AddWithValue("@coverage", trackedWriter ? (object)1 : DBNull.Value);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != identity.InstanceEpoch) return false;
        if (!await VerifyDiagnosticScopeAsync(cmd, identity, ct).ConfigureAwait(false)) return false;
        if (_diagnosticScope != null && (token.Length == 0 || trackedWriter)) return false;
        // A pending acquisition record is inventory, NOT authorization to release.
        // Both inserts commit together; a duplicate account rolls back the evidence.
        cmd.CommandText = @"INSERT INTO gateway_recovery
            (recovery_id,server_id,instance_epoch,instance_id,kind,subject_id,owner_id,world_id,zone_id,zone_generation,ownership_epoch,transfer_id,redis_lease_token,account_exposure,writer_coverage_version)
            VALUES (@id,@server,@epoch,@instance,1,@account,@owner,@world,0,'00000000000000000000000000000000',0,'00000000000000000000000000000000',@token,0,@coverage)";
        try
        {
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            cmd.CommandText = "INSERT INTO world_account_session (account_id,owner_id) VALUES (@account,@owner)";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            // A duplicate recovery ID is not a successful acquisition replay.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return false;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
