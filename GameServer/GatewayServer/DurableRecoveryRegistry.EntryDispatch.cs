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
    // 0: not armed, 1: external effects possible, 2: closed before dispatch.
    // Only the original coordinator may close; never infer closure after restart.
    internal async Task<bool> SetEntryDispatchAsync(ProducerIdentity producer, Guid attempt, ulong character, bool arm, CancellationToken ct)
    {
        producer.Validate();
        if (attempt == Guid.Empty || character == 0) return false;
#if USE_MYSQL
        await using var db = new MySqlConnection(_connectionString);
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
        cmd.Parameters.AddWithValue("@attempt", attempt.ToString("N"));
        cmd.Parameters.AddWithValue("@char", character);
        cmd.Parameters.AddWithValue("@state", arm ? 1 : 2);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != producer.InstanceEpoch) return false;
        cmd.CommandText = @"UPDATE gateway_entry_attempt e JOIN gateway_recovery a ON a.recovery_id=e.account_recovery_id
 JOIN world_account_session s ON s.account_id=a.subject_id AND s.owner_id=a.owner_id
 SET e.dispatch_state=@state WHERE e.attempt_id=@attempt AND e.char_id=@char AND e.zone_recovery_id IS NULL
 AND e.dispatch_state=0 AND a.kind=1 AND a.owner_id=a.recovery_id AND a.recovery_phase=0 AND a.account_exposure=1
 AND a.server_id=@server AND a.instance_id=@instance AND a.instance_epoch=@epoch";
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
