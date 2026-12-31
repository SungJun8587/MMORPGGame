using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;
using Game.ZoneCommon;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal sealed partial class DurableRecoveryRegistry
{
    // Non-null only for the isolated claim diagnostic. Never enables gameplay or replay.
    private readonly TopologyScope? _diagnosticScope;
    private readonly Guid _diagnosticGuardOwner;
    private readonly bool _concurrentFixture;

    // Provision the mapping and producer epoch offline. Startup only consumes
    // the existing exact identity, under the existing DB-wide + channel guards.
    internal async Task<ProducerIdentity?> BindDiagnosticRunAsync(CancellationToken ct)
    {
        var scope = _diagnosticScope;
        if (scope == null || scope.GatewayId <= 0 || _diagnosticGuardOwner == Guid.Empty) return null;
#if USE_MYSQL
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        AddDiagnosticScope(cmd, scope);
        cmd.CommandText = @"SELECT s.server_id,p.instance_epoch,p.instance_id
            FROM gateway_recovery_producer_scope s
            JOIN producer_identity p ON p.server_id=s.server_id
            WHERE s.group_id=@scopeGroup AND s.channel_id=@scopeChannel AND s.gateway_id=@scopeGateway FOR UPDATE";
        ProducerIdentity producer;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) ||
                !Guid.TryParseExact(reader.GetString(0), "N", out var server) ||
                !Guid.TryParseExact(reader.GetString(2), "N", out var instance)) return null;
            producer = new ProducerIdentity(server, reader.GetFieldValue<ulong>(1), instance);
            producer.Validate();
            if (await reader.ReadAsync(ct).ConfigureAwait(false)) return null; // ambiguous scope
        }
        if (!await VerifyDiagnosticGuardsAsync(cmd, ct).ConfigureAwait(false)) return null;
        cmd.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
        cmd.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
        // Do not reuse an epoch that has previously produced recovery records,
        // even if no diagnostic run row exists for that historical writer.
        cmd.CommandText = @"SELECT
            (SELECT COUNT(*) FROM gateway_recovery WHERE server_id=@server AND instance_epoch>=@epoch) +
            (SELECT COUNT(*) FROM gateway_diagnostic_run WHERE server_id=@server AND instance_epoch>=@epoch) +
            (SELECT COUNT(*) FROM player_ownership_producer WHERE server_id=@server AND instance_epoch>=@epoch) +
            (SELECT COUNT(*) FROM player_final_receipt_producer WHERE server_id=@server AND instance_epoch>=@epoch)";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return null;
        cmd.CommandText = @"INSERT INTO gateway_diagnostic_run
            (server_id,instance_epoch,instance_id,group_id,channel_id,gateway_id)
            VALUES (@server,@epoch,@instance,@scopeGroup,@scopeChannel,@scopeGateway)";
        try
        {
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return null;
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return null; }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return producer;
#else
        await Task.CompletedTask;
        return null;
#endif
    }

    // Disposable integration harness only. This is NOT an external writer fence,
    // an operator command, or a production restart capability. No runtime caller.
    // The fixture runner owns both the MySQL instance and all writer processes.
    internal async Task<ProducerIdentity?> RotateDiagnosticFixtureAsync(
        ProducerIdentity previous, Guid nextInstance, CancellationToken ct)
    {
        var scope = _diagnosticScope;
        if (scope == null || _diagnosticGuardOwner == Guid.Empty ||
            nextInstance == Guid.Empty || nextInstance == previous.InstanceId ||
            previous.InstanceEpoch == ulong.MaxValue) return null;
        previous.Validate();
#if USE_MYSQL
        var settings = new MySqlConnectionStringBuilder(_connectionString);
        if (settings.Server != "127.0.0.1" || settings.Port != 23306 ||
            settings.UserID != "recovery_test" ||
            (scope.GroupId != 1 && scope.GroupId != 2) ||
            (settings.Database != $"cfg12_test_restart_g{scope.GroupId}" &&
             settings.Database != $"cfg32_process_g{scope.GroupId}_cfg05_dev"))
            return null;
        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 5;
        cmd.Parameters.AddWithValue("@server", previous.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", previous.InstanceEpoch);
        cmd.Parameters.AddWithValue("@instance", previous.InstanceId.ToString("N"));
        cmd.Parameters.AddWithValue("@next", nextInstance.ToString("N"));
        cmd.Parameters.AddWithValue("@nextEpoch", previous.InstanceEpoch + 1);
        cmd.CommandText = @"SELECT instance_epoch FROM producer_identity
            WHERE server_id=@server AND instance_epoch=@epoch AND instance_id=@instance FOR UPDATE";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) == null) return null;
        if (!await VerifyBoundDiagnosticRunAsync(cmd, scope, previous.InstanceId, ct).ConfigureAwait(false))
            return null;

        // Reject all gameplay data, active or ambiguous recovery, and unexplained
        // historical producer records. Diagnostic history is preserved forever.
        cmd.CommandText = @"SELECT
            (SELECT COUNT(*) FROM gateway_startup_guard WHERE id<>1) +
            (SELECT COUNT(*) FROM world_account_session) +
            (SELECT COUNT(*) FROM players) +
            (SELECT COUNT(*) FROM player_ownership) +
            (SELECT COUNT(*) FROM player_save_version) +
            (SELECT COUNT(*) FROM player_journal_receipt) +
            (SELECT COUNT(*) FROM player_ownership_producer) +
            (SELECT COUNT(*) FROM player_final_receipt_producer) +
            (SELECT COUNT(*) FROM gateway_diagnostic_run WHERE instance_id=@next) +
            (SELECT COUNT(*) FROM producer_identity WHERE instance_id=@next) +
            (SELECT COUNT(*) FROM gateway_diagnostic_run d
                LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
                LEFT JOIN producer_identity p ON p.server_id=d.server_id
                WHERE s.server_id IS NULL OR p.server_id IS NULL
                OR s.group_id<>d.group_id OR s.channel_id<>d.channel_id OR s.gateway_id<>d.gateway_id
                OR d.group_id<>@scopeGroup OR p.instance_epoch<d.instance_epoch
                OR (p.instance_epoch=d.instance_epoch AND p.instance_id<>d.instance_id)) +
            (SELECT COUNT(*) FROM gateway_recovery r
                LEFT JOIN gateway_diagnostic_run d ON d.server_id=r.server_id
                    AND d.instance_epoch=r.instance_epoch AND d.instance_id=r.instance_id
                WHERE d.server_id IS NULL OR r.world_id<>d.group_id OR r.kind<>1
                OR r.recovery_id<>r.owner_id OR r.subject_id=0 OR r.zone_id<>0
                OR r.ownership_epoch<>0 OR r.zone_generation<>'00000000000000000000000000000000'
                OR r.transfer_id<>'00000000000000000000000000000000'
                OR r.account_exposure IS NULL OR r.account_exposure<>0
                OR r.recovery_phase<>2 OR r.redis_lease_token IS NULL
                OR CHAR_LENGTH(r.redis_lease_token)<>32
                OR r.sql_released_utc IS NULL OR r.completed_utc IS NULL
                OR r.completed_utc<r.sql_released_utc)";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0) return null;

        // All three changes commit together. Failure or an uncertain commit is
        // not retried; the fixture runner must fail and retain its test result.
        cmd.CommandText = @"UPDATE producer_identity SET instance_epoch=@nextEpoch,instance_id=@next
            WHERE server_id=@server AND instance_epoch=@epoch AND instance_id=@instance";
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return null;
        cmd.CommandText = @"DELETE FROM gateway_channel_startup_guard
            WHERE group_id=@scopeGroup AND channel_id=@scopeChannel AND gateway_id=@scopeGateway AND owner_id=@guardOwner";
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return null;
        cmd.CommandText = "SELECT COUNT(*) FROM gateway_channel_startup_guard";
        long remaining = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        if (!_concurrentFixture && remaining != 0) return null;
        if (remaining == 0)
        {
            cmd.CommandText = "DELETE FROM gateway_startup_guard WHERE id=1 AND owner_id=@guardOwner";
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) return null;
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new ProducerIdentity(previous.ServerId, previous.InstanceEpoch + 1, nextInstance);
#else
        await Task.CompletedTask;
        return null;
#endif
    }

#if USE_MYSQL
    private static void AddDiagnosticScope(MySqlCommand cmd, TopologyScope scope)
    {
        cmd.Parameters.AddWithValue("@scopeGroup", scope.GroupId);
        cmd.Parameters.AddWithValue("@scopeChannel", scope.ChannelId);
        cmd.Parameters.AddWithValue("@scopeGateway", scope.GatewayId);
    }

    // Called inside the existing producer-locked transaction before any account mutation.
    private async Task<bool> VerifyDiagnosticScopeAsync(MySqlCommand cmd, RecoveryIdentity identity, CancellationToken ct)
    {
        var scope = _diagnosticScope;
        if (scope == null) return true;
        if (identity.Kind != RecoveryKind.AccountRelease || identity.WorldId != (uint)scope.GroupId) return false;
        return await VerifyBoundDiagnosticRunAsync(cmd, scope, identity.InstanceId, ct).ConfigureAwait(false);
    }

    // Producer row is locked by every caller before the guard rows. Use this
    // order consistently in binding, admission, acquisition, release and proof.
    private async Task<bool> VerifyBoundDiagnosticRunAsync(MySqlCommand cmd, TopologyScope scope, Guid instance, CancellationToken ct)
    {
        AddDiagnosticScope(cmd, scope);
        if (!await VerifyDiagnosticGuardsAsync(cmd, ct).ConfigureAwait(false)) return false;
        cmd.CommandText = @"SELECT d.instance_id FROM gateway_diagnostic_run d
            JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
              AND s.group_id=d.group_id AND s.channel_id=d.channel_id AND s.gateway_id=d.gateway_id
            WHERE d.server_id=@server AND d.instance_epoch=@epoch AND d.instance_id=@instance
              AND d.group_id=@scopeGroup AND d.channel_id=@scopeChannel AND d.gateway_id=@scopeGateway FOR UPDATE";
        return string.Equals(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string,
            instance.ToString("N"), StringComparison.Ordinal);
    }

    // No guard creation, deletion, or recovery in this method. Check the exact
    // owner of both persistent claims under row locks before any mutation.
    private async Task<bool> VerifyDiagnosticGuardsAsync(MySqlCommand cmd, CancellationToken ct)
    {
        if (_diagnosticGuardOwner == Guid.Empty) return false;
        string owner = _diagnosticGuardOwner.ToString("N");
        cmd.Parameters.AddWithValue("@guardOwner", owner);
        cmd.CommandText = "SELECT owner_id FROM gateway_startup_guard WHERE id=1 AND owner_id=@guardOwner FOR UPDATE";
        if (!string.Equals(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string, owner, StringComparison.Ordinal))
            return false;
        cmd.CommandText = @"SELECT owner_id FROM gateway_channel_startup_guard
            WHERE group_id=@scopeGroup AND channel_id=@scopeChannel AND gateway_id=@scopeGateway
              AND owner_id=@guardOwner FOR UPDATE";
        if (!string.Equals(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string, owner, StringComparison.Ordinal))
            return false;
        // Normal diagnostic is single-active; only the exact disposable fixture can share the anchor.
        cmd.CommandText = _concurrentFixture
            ? @"SELECT COUNT(*) FROM gateway_channel_startup_guard
                WHERE owner_id<>@guardOwner OR group_id<>@scopeGroup
                OR gateway_id<>group_id*100+channel_id OR channel_id NOT BETWEEN 1 AND IF(group_id=1,2,1)"
            : "SELECT COUNT(*) FROM gateway_channel_startup_guard";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) == (_concurrentFixture ? 0 : 1);
    }
#endif
}
