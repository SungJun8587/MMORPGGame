using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Persistence;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal sealed partial class DurableRecoveryRegistry
{
    // Offline startup gate only. No pending row authorizes account release.
    internal async Task<bool> VerifyPendingAccountsAsync(ProducerIdentity producer, uint world, CancellationToken ct)
    {
        producer.Validate();
#if USE_MYSQL
        if (world == 0) return false;
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@world", world);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != producer.InstanceEpoch) return false;
        // Account ownership is database-scoped. Include other producers and legacy claims.
        cmd.CommandText = @"SELECT
 (SELECT COUNT(*) FROM gateway_recovery WHERE kind=1 AND world_id=@world AND recovery_phase=0),
 (SELECT COUNT(*) FROM world_account_session),
 (SELECT COUNT(*) FROM world_account_session a WHERE NOT EXISTS
   (SELECT 1 FROM gateway_recovery r WHERE r.kind=1 AND r.world_id=@world AND r.subject_id=a.account_id
    AND r.owner_id=a.owner_id AND r.recovery_phase=0)),
 (SELECT COUNT(*) FROM gateway_recovery r WHERE r.kind=1 AND r.world_id=@world AND r.recovery_phase=0
   AND NOT EXISTS (SELECT 1 FROM world_account_session a WHERE a.account_id=r.subject_id AND a.owner_id=r.owner_id))";
        long pending, claims, unmatched, absent;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return false;
            pending = reader.GetInt64(0);
            claims = reader.GetInt64(1);
            unmatched = reader.GetInt64(2);
            absent = reader.GetInt64(3);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        LogManager.Info("[PendingRecovery] pending={0} claims={1} unmatchedClaims={2} pendingWithoutExactOwner={3}; no ownership changed.", pending, claims, unmatched, absent);
        return pending == 0 && claims == 0;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
