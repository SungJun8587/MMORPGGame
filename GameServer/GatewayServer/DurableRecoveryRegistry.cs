using System;
using System.Threading;
using System.Data;
using Game.Persistence;
using System.Threading.Tasks;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

// Inventory only: never use presence of a record as removal proof.
internal enum RecoveryKind : byte { AccountRelease = 1, ZoneReservation = 2 }
internal sealed record RecoveryIdentity(Guid RecoveryId, Guid ServerId, ulong InstanceEpoch,
    Guid InstanceId, RecoveryKind Kind, ulong SubjectId, Guid OwnerId, uint WorldId,
    uint ZoneId, Guid ZoneGeneration, ulong OwnershipEpoch, Guid TransferId)
{
    internal bool IsValid => RecoveryId != Guid.Empty && ServerId != Guid.Empty &&
        InstanceEpoch != 0 && InstanceId != Guid.Empty && SubjectId != 0 &&
        OwnerId != Guid.Empty && WorldId != 0 && (Kind switch
        {
            RecoveryKind.AccountRelease => ZoneId == 0 && ZoneGeneration == Guid.Empty &&
                OwnershipEpoch == 0 && TransferId == Guid.Empty,
            RecoveryKind.ZoneReservation => ZoneId != 0 && ZoneGeneration != Guid.Empty &&
                OwnershipEpoch != 0 && TransferId != Guid.Empty,
            _ => false
        });
}

internal sealed partial class DurableRecoveryRegistry
{
    private readonly string _connectionString;
    internal DurableRecoveryRegistry(string connectionString, Game.ZoneCommon.TopologyScope? diagnosticScope = null,
        Guid diagnosticGuardOwner = default, bool concurrentFixture = false)
    {
        _connectionString = connectionString;
        _diagnosticScope = diagnosticScope;
        _diagnosticGuardOwner = diagnosticGuardOwner;
        _concurrentFixture = concurrentFixture;
        if (concurrentFixture && (diagnosticScope == null || !GatewayChannelStartupGuard.IsConcurrentFixture(connectionString, diagnosticScope)))
            throw new ArgumentException("Concurrent diagnostic requires exact process fixture.");
    }

    internal async Task<bool> IsCurrentAsync(ProducerIdentity producer, CancellationToken ct)
    {
        producer.Validate();
#if USE_MYSQL
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 5;
        if (_diagnosticScope != null)
        {
            // Same row/guard locks as account mutations; observation is only local
            // SQL admission, not a proof that Redis or remote writers are fenced.
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            command.Transaction = tx;
            command.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_epoch=@epoch AND instance_id=@instance FOR UPDATE";
            command.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
            command.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
            command.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) return false;
            if (!await VerifyBoundDiagnosticRunAsync(command, _diagnosticScope, producer.InstanceId, ct).ConfigureAwait(false))
                return false;
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return true;
        }
        command.CommandText = "SELECT COUNT(*) FROM producer_identity WHERE server_id=@server AND instance_epoch=@epoch AND instance_id=@instance";
        command.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
        command.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
        command.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 1;
#else
        await Task.CompletedTask;
        return false;
#endif
    }

    // Only the live release worker may call this, after its local release proof.
    // The registry row alone is not authorization. SQL release and phase are atomic.
    internal async Task<bool> ReleaseAccountSqlAsync(ProducerIdentity producer, RecoveryIdentity identity, CancellationToken ct, string? diagnosticToken = null)
    {
        if (!identity.IsValid || identity.Kind != RecoveryKind.AccountRelease ||
            identity.RecoveryId != identity.OwnerId || producer.ServerId != identity.ServerId ||
            producer.InstanceEpoch != identity.InstanceEpoch || producer.InstanceId != identity.InstanceId) return false;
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
        cmd.Parameters.AddWithValue("@account", identity.SubjectId);
        cmd.Parameters.AddWithValue("@owner", identity.OwnerId.ToString("N"));
        cmd.Parameters.AddWithValue("@world", identity.WorldId);
        cmd.CommandText = "SELECT instance_epoch FROM producer_identity WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != identity.InstanceEpoch) return false;
        if (!await VerifyDiagnosticScopeAsync(cmd, identity, ct).ConfigureAwait(false)) return false;
        cmd.CommandText = @"SELECT recovery_phase FROM gateway_recovery WHERE recovery_id=@id
            AND server_id=@server AND instance_epoch=@epoch AND instance_id=@instance
            AND kind=1 AND subject_id=@account AND owner_id=@owner AND world_id=@world
            AND zone_id=0 AND zone_generation='00000000000000000000000000000000'
            AND ownership_epoch=0 AND transfer_id='00000000000000000000000000000000' FOR UPDATE";
        // Diagnostic release requires the original never-exposed acquisition and Redis token.
        if (_diagnosticScope != null)
        {
            if (!Guid.TryParseExact(diagnosticToken, "N", out var parsed) || parsed == Guid.Empty) return false;
            cmd.Parameters.AddWithValue("@diagnosticToken", diagnosticToken);
            cmd.CommandText = cmd.CommandText.Replace(" FOR UPDATE",
                " AND account_exposure=0 AND redis_lease_token=@diagnosticToken FOR UPDATE");
        }
        var phase = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (phase == null || phase == DBNull.Value) return false;
        int state = Convert.ToInt32(phase);
        if (state != 0 && state != 1 && state != 2) return false;
        if (state == 0)
        {
            cmd.CommandText = "DELETE FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 1) return false;
        }
        cmd.CommandText = "SELECT COUNT(*) FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return false;
        if (state == 0)
        {
            cmd.CommandText = "UPDATE gateway_recovery SET recovery_phase=1, sql_released_utc=UTC_TIMESTAMP(6) WHERE recovery_id=@id AND recovery_phase=0";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }

    // Caller must reuse the same RecoveryId after uncertain outcomes. OwnerId is
    // account owner for AccountRelease, reservation ID for ZoneReservation.
    internal async Task<bool> RecordAsync(ProducerIdentity producer, RecoveryIdentity identity, CancellationToken ct, ulong? zoneAccount = null, Guid? accountRecoveryId = null, Guid? entryAttemptId = null, ulong? zoneSession = null)
    {
        if (zoneSession.HasValue && (zoneSession.Value == 0 || identity.Kind != RecoveryKind.ZoneReservation)) return false;
        if (entryAttemptId.HasValue && (!accountRecoveryId.HasValue || entryAttemptId == Guid.Empty)) return false;
        if (zoneAccount.HasValue && (zoneAccount.Value == 0 || identity.Kind != RecoveryKind.ZoneReservation)) return false;
        if (accountRecoveryId.HasValue && (!zoneAccount.HasValue || accountRecoveryId.Value == Guid.Empty)) return false;
        if (_diagnosticScope != null) return false; // original acquisition is the only diagnostic evidence
        ArgumentNullException.ThrowIfNull(producer);
        producer.Validate();
        if (producer.ServerId != identity.ServerId || producer.InstanceEpoch != identity.InstanceEpoch ||
            producer.InstanceId != identity.InstanceId) return false;
        if (!identity.IsValid) throw new ArgumentException("Invalid recovery identity", nameof(identity));
#if USE_MYSQL
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        // Same row lock as AdvanceProducerAsync: rotation cannot interleave with recording.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        command.CommandText = @"INSERT INTO gateway_recovery
            (recovery_id,server_id,instance_epoch,instance_id,kind,subject_id,owner_id,world_id,zone_id,zone_generation,ownership_epoch,transfer_id,zone_session_id)
            VALUES (@id,@server,@epoch,@instance,@kind,@subject,@owner,@world,@zone,@generation,@ownership,@transfer,@zoneSession)";
        command.Parameters.AddWithValue("@id", identity.RecoveryId.ToString("N"));
        command.Parameters.AddWithValue("@server", identity.ServerId.ToString("N"));
        command.Parameters.AddWithValue("@epoch", identity.InstanceEpoch);
        command.Parameters.AddWithValue("@instance", identity.InstanceId.ToString("N"));
        command.Parameters.AddWithValue("@kind", (byte)identity.Kind);
        command.Parameters.AddWithValue("@subject", identity.SubjectId);
        command.Parameters.AddWithValue("@owner", identity.OwnerId.ToString("N"));
        command.Parameters.AddWithValue("@world", identity.WorldId);
        command.Parameters.AddWithValue("@zone", identity.ZoneId);
        command.Parameters.AddWithValue("@generation", identity.ZoneGeneration.ToString("N"));
        command.Parameters.AddWithValue("@ownership", identity.OwnershipEpoch);
        command.Parameters.AddWithValue("@transfer", identity.TransferId.ToString("N"));
        command.Parameters.AddWithValue("@zoneSession", (object?)zoneSession ?? DBNull.Value);
        var insertSql = command.CommandText;
        command.CommandText = @"SELECT instance_epoch FROM producer_identity
            WHERE server_id=@server AND instance_id=@instance FOR UPDATE";
        var epoch = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (epoch == null || epoch == DBNull.Value || Convert.ToUInt64(epoch) != producer.InstanceEpoch)
            return false;
        command.CommandText = insertSql;
        bool inserted = false;
        try { inserted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1; }
        catch (MySqlException ex) when (ex.Number == 1062) { }
        // Never overwrite an existing identity. Verify every immutable field.
        command.CommandText = @"SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id
            AND server_id=@server AND instance_epoch=@epoch AND instance_id=@instance
            AND kind=@kind AND subject_id=@subject AND owner_id=@owner AND world_id=@world
            AND zone_id=@zone AND zone_generation=@generation AND ownership_epoch=@ownership AND transfer_id=@transfer AND (zone_session_id <=> @zoneSession)";
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (result == null || result == DBNull.Value || Convert.ToInt64(result) != 1) return false;
        if (identity.Kind == RecoveryKind.ZoneReservation)
        {
            command.CommandText = "SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id AND recovery_phase=0 AND completed_utc IS NULL";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        }
        if (zoneAccount.HasValue)
        {
            command.Parameters.AddWithValue("@zoneAccount", zoneAccount.Value);
            command.CommandText = @"INSERT INTO gateway_zone_account_intent (zone_recovery_id,account_id)
                VALUES (@id,@zoneAccount) ON DUPLICATE KEY UPDATE account_id=account_id";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            command.CommandText = @"SELECT COUNT(*) FROM gateway_zone_account_intent
                WHERE zone_recovery_id=@id AND account_id=@zoneAccount";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        }
        if (accountRecoveryId.HasValue)
        {
            command.Parameters.AddWithValue("@accountRecovery", accountRecoveryId.Value.ToString("N"));
            command.CommandText = @"SELECT a.recovery_id FROM gateway_recovery a
                JOIN gateway_account_character_intent c ON c.account_recovery_id=a.recovery_id
                JOIN world_account_session w ON w.account_id=a.subject_id AND w.owner_id=a.owner_id
                WHERE a.recovery_id=@accountRecovery AND a.owner_id=@accountRecovery
                AND a.kind=1 AND a.subject_id=@zoneAccount AND a.world_id=@world
                AND a.server_id=@server AND a.instance_epoch=@epoch AND a.instance_id=@instance
                AND a.recovery_phase=0 AND a.completed_utc IS NULL AND a.account_exposure=1
                AND a.redis_lease_token IS NOT NULL AND c.char_id=@subject FOR UPDATE";
            if (!string.Equals(await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string,
                accountRecoveryId.Value.ToString("N"), StringComparison.Ordinal)) return false;
            if (inserted)
            {
                command.CommandText = @"INSERT INTO gateway_zone_account_owner (zone_recovery_id,account_recovery_id)
                    VALUES (@id,@accountRecovery)";
                if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
            }
            command.CommandText = @"SELECT COUNT(*) FROM gateway_zone_account_owner
                WHERE zone_recovery_id=@id AND account_recovery_id=@accountRecovery";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
        }
        else if (identity.Kind == RecoveryKind.ZoneReservation)
        {
            command.CommandText = "SELECT COUNT(*) FROM gateway_zone_account_owner WHERE zone_recovery_id=@id";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return false;
        }
        if (identity.Kind == RecoveryKind.ZoneReservation)
        {
            if (entryAttemptId.HasValue)
            {
                command.Parameters.AddWithValue("@attempt", entryAttemptId.Value.ToString("N"));
                if (inserted)
                {
                    command.CommandText = @"UPDATE gateway_entry_attempt SET zone_recovery_id=@id
                        WHERE attempt_id=@attempt AND account_recovery_id=@accountRecovery
                        AND char_id=@subject AND zone_recovery_id IS NULL AND dispatch_state=1";
                    if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return false;
                }
                command.CommandText = @"SELECT COUNT(*) FROM gateway_entry_attempt WHERE attempt_id=@attempt
                    AND account_recovery_id=@accountRecovery AND char_id=@subject AND zone_recovery_id=@id AND dispatch_state=1";
                if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 1) return false;
            }
            else
            {
                command.CommandText = "SELECT COUNT(*) FROM gateway_entry_attempt WHERE zone_recovery_id=@id";
                if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return false;
            }
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
#else
        await Task.CompletedTask;
        throw new NotSupportedException("Recovery registry requires MySQL.");
#endif
    }
}
