using System;
using System.Data;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Game.Persistence;
#if USE_MYSQL
using MySqlConnector;
#endif
namespace Game.GatewayServer;
internal sealed partial class DurableRecoveryRegistry
{
    // Diagnostic only. External fencing and writer coverage are NOT established here.
    // Never use this result as authorization to delete a claim.
    internal async Task<bool> ObserveExposedRecoveryPrerequisitesAsync(ProducerIdentity current,
        RecoveryIdentity account, uint world, IRedisCommandSender redis, CancellationToken ct)
        => await CheckExposedRecoveryAsync(current, account, world, redis, ct, false).ConfigureAwait(false);

    // Offline integration only. Caller must independently fence all old writers,
    // drain outstanding requests and verify the authoritative Redis primary.
    // No startup caller: the assertion is not itself proof of external fencing.
    internal Task<bool> ReleaseExposedAccountOfflineAsync(ProducerIdentity current,
        RecoveryIdentity account, uint world, IRedisCommandSender redis,
        bool externalFenceConfirmed, CancellationToken ct)
        => externalFenceConfirmed
            ? CheckExposedRecoveryAsync(current, account, world, redis, ct, true)
            : Task.FromResult(false);

    private async Task<bool> CheckExposedRecoveryAsync(ProducerIdentity current,
        RecoveryIdentity account, uint world, IRedisCommandSender redis, CancellationToken ct, bool release)
    {
        current.Validate();
        if (!account.IsValid || account.Kind != RecoveryKind.AccountRelease || account.OwnerId != account.RecoveryId ||
            world == 0 || account.WorldId != world || account.ServerId != current.ServerId ||
            account.InstanceEpoch >= current.InstanceEpoch || account.InstanceId == current.InstanceId) return false;
#if USE_MYSQL
        await using var db = new MySqlConnection(_connectionString);
        await db.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@server", current.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@instance", current.InstanceId.ToString("N"));
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != current.InstanceEpoch) return false;
        cmd.Parameters.AddWithValue("@id", account.RecoveryId.ToString("N"));
        cmd.Parameters.AddWithValue("@oldEpoch", account.InstanceEpoch);
        cmd.Parameters.AddWithValue("@oldInstance", account.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@world", world);
        cmd.Parameters.AddWithValue("@account", account.SubjectId);
        cmd.CommandText = @"SELECT redis_lease_token,recovery_phase,sql_released_utc,completed_utc FROM gateway_recovery
WHERE recovery_id=@id AND owner_id=@id AND kind=1 AND subject_id=@account
AND server_id=@server AND instance_epoch=@oldEpoch AND instance_id=@oldInstance AND world_id=@world
AND writer_coverage_version=1 AND account_exposure=1
AND zone_id=0 AND ownership_epoch=0 AND zone_generation='00000000000000000000000000000000'
AND transfer_id='00000000000000000000000000000000' FOR UPDATE";
        string token;
        int phase;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0)) return false;
            token = reader.GetString(0);
            phase = reader.GetInt32(1);
            if (phase == 0 ? (!reader.IsDBNull(2) || !reader.IsDBNull(3)) :
                phase == 1 ? (reader.IsDBNull(2) || !reader.IsDBNull(3)) :
                phase == 2 ? (reader.IsDBNull(2) || reader.IsDBNull(3)) : true) return false;
        }
        if (!Guid.TryParseExact(token, "N", out var lease) || lease == Guid.Empty || redis == null) return false;
        cmd.CommandText = "SELECT owner_id FROM world_account_session WHERE account_id=@account FOR UPDATE";
        var owner = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (phase != 0)
        {
            // A committed release is historical evidence, not permission to delete a new owner.
            // Diagnostic preflight remains pending-only. Replay owns phase 1 -> 2.
            if (!release || string.Equals(owner, account.OwnerId.ToString("N"), StringComparison.Ordinal)) return false;
            using var retryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retryDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            var retryKey = FormattableString.Invariant($"mmorpg:world:{world}:account:{account.SubjectId}:lease");
            var observed = await ObserveOldLease.RunAsync(redis, new[] { retryKey }, new[] { token },
                () => !retryDeadline.IsCancellationRequested).WaitAsync(retryDeadline.Token).ConfigureAwait(false);
            if (retryDeadline.IsCancellationRequested || observed.Type != RedisType.Integer || observed.Int64Val != 0) return false;
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        if (!string.Equals(owner, account.OwnerId.ToString("N"), StringComparison.Ordinal)) return false;
        if (!await CheckLinkedHistoryAsync(db, tx, account, ct, requireAttempts: true).ConfigureAwait(false)) return false;
        // Bounded inventory; do not silently accept a partial history.
        var reservations = new List<(Guid Id, uint Zone, Guid Generation, bool Final, ulong Character, ulong Session)>();
        cmd.CommandText = @"SELECT z.recovery_id,z.zone_id,z.zone_generation,z.zone_final_revision,z.subject_id,z.zone_session_id
FROM gateway_zone_account_owner l JOIN gateway_recovery z ON z.recovery_id=l.zone_recovery_id
WHERE l.account_recovery_id=@id ORDER BY z.recovery_id LIMIT 129";
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id) || id == Guid.Empty ||
                    reader.GetUInt32(1) == 0 || !Guid.TryParseExact(reader.GetString(2), "N", out var generation) ||
                    generation == Guid.Empty || reader.GetUInt64(4) == 0 || reader.IsDBNull(5) || reader.GetUInt64(5) == 0) return false;
                reservations.Add((id, reader.GetUInt32(1), generation, !reader.IsDBNull(3), reader.GetUInt64(4), reader.GetUInt64(5)));
            }
        }
        if (reservations.Count > 128) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        foreach (var row in reservations)
        {
            var manager = new RedisZoneAdmissionManager(redis, world, row.Zone, row.Generation);
            var state = await manager.ObserveReservationForSessionAsync(row.Id, row.Session, row.Character, budget.Token).ConfigureAwait(false);
            if (state != ZoneReservationObservation.ClaimTombstone &&
                (row.Final || state != ZoneReservationObservation.SeenInactive)) return false;
        }
        // Observe the account lease last. Neither observation authorizes deletion.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var key = FormattableString.Invariant($"mmorpg:world:{world}:account:{account.SubjectId}:lease");
        var result = await ObserveOldLease.RunAsync(redis, new[] { key }, new[] { token },
            () => !deadline.IsCancellationRequested).WaitAsync(deadline.Token).ConfigureAwait(false);
        if (deadline.IsCancellationRequested || result.Type != RedisType.Integer || result.Int64Val != 0) return false;
        if (release)
        {
            // Recheck history after remote observations. All supported registry writers
            // serialize on the producer row; external fencing remains mandatory.
            if (!await CheckLinkedHistoryAsync(db, tx, account, ct, requireAttempts: true).ConfigureAwait(false)) return false;
            cmd.Parameters.AddWithValue("@token", token);
            cmd.CommandText = "DELETE FROM world_account_session WHERE account_id=@account AND owner_id=@id";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            cmd.CommandText = @"UPDATE gateway_recovery SET recovery_phase=1,sql_released_utc=UTC_TIMESTAMP(6)
WHERE recovery_id=@id AND owner_id=@id AND kind=1 AND subject_id=@account
AND server_id=@server AND instance_epoch=@oldEpoch AND instance_id=@oldInstance AND world_id=@world
AND writer_coverage_version=1 AND recovery_phase=0 AND account_exposure=1
AND redis_lease_token=@token AND completed_utc IS NULL AND sql_released_utc IS NULL
AND zone_id=0 AND ownership_epoch=0 AND zone_generation='00000000000000000000000000000000'
AND transfer_id='00000000000000000000000000000000'
AND NOT EXISTS (SELECT 1 FROM world_account_session WHERE account_id=@account AND owner_id=@id)";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
