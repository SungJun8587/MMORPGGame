using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Persistence;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal sealed partial class DurableRecoveryRegistry
{
    // Read-only Redis observation: never delete a lease during restart replay.
    

    // Requires externally fenced old processes and the same authoritative Redis primary/database.
    // Only explicitly never-marked phase 0 records from older epochs are eligible.
    internal async Task<bool> ReplayNeverExposedAccountsAsync(ProducerIdentity producer, uint world,
        IRedisCommandSender redis, CancellationToken ct)
    {
        producer.Validate();
#if USE_MYSQL
        if (world == 0) return false;
        int released = 0;
        for (int i = 0; i <= 128; ++i)
        {
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandTimeout = 5;
            cmd.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
            cmd.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
            cmd.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
            cmd.Parameters.AddWithValue("@world", world);
            cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
            var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != producer.InstanceEpoch) return false;
            cmd.CommandText = @"SELECT recovery_id, subject_id, owner_id, redis_lease_token
FROM gateway_recovery WHERE server_id=@server AND instance_epoch<@epoch AND world_id=@world
AND kind=1 AND recovery_phase=0 AND account_exposure=0 ORDER BY instance_epoch,recovery_id LIMIT 1 FOR UPDATE";
            string id, owner, token;
            ulong account;
            await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    LogManager.Info("[NeverExposedRecovery] released={0}; never-marked older account batch exhausted.", released);
                    return true;
                }
                id = reader.GetString(0);
                account = reader.GetUInt64(1);
                owner = reader.GetString(2);
                if (reader.IsDBNull(3)) return false;
                token = reader.GetString(3);
            }
            if (i == 128) return false;
            if (account == 0 || id != owner || !Guid.TryParseExact(owner, "N", out var ownerId) || ownerId == Guid.Empty ||
                (token.Length != 0 && (!Guid.TryParseExact(token, "N", out var leaseId) || leaseId == Guid.Empty))) return false;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@owner", owner);
            cmd.Parameters.AddWithValue("@account", account);
            cmd.Parameters.AddWithValue("@token", token);
            cmd.CommandText = "SELECT COUNT(*) FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
            if (token.Length != 0)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                var key = FormattableString.Invariant($"mmorpg:world:{world}:account:{account}:lease");
                var result = await ObserveOldLease.RunAsync(redis, new[] { key }, new[] { token },
                    () => !deadline.IsCancellationRequested).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (deadline.IsCancellationRequested || result.Type != RedisType.Integer || result.Int64Val != 0) return false;
            }
            // Only the exact old owner may be removed; the exposure marker is locked above.
            cmd.CommandText = "DELETE FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            cmd.CommandText = @"UPDATE gateway_recovery SET recovery_phase=1, sql_released_utc=UTC_TIMESTAMP(6)
WHERE recovery_id=@id AND server_id=@server AND instance_epoch<@epoch AND world_id=@world
AND kind=1 AND recovery_phase=0 AND account_exposure=0 AND subject_id=@account AND owner_id=@owner AND redis_lease_token=@token
AND zone_id=0 AND ownership_epoch=0 AND zone_generation='00000000000000000000000000000000'
AND transfer_id='00000000000000000000000000000000' AND sql_released_utc IS NULL AND completed_utc IS NULL
AND NOT EXISTS (SELECT 1 FROM world_account_session WHERE account_id=@account AND owner_id=@owner)";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            await tx.CommitAsync(ct).ConfigureAwait(false);
            released++;
        }
        LogManager.Warning("[NeverExposedRecovery] batch limit reached; rerun offline after inspecting remaining records.");
        return false;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
