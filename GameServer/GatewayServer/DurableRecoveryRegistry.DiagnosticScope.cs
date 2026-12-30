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

    // Provision the mapping and producer epoch offline. Startup only consumes
    // the existing exact identity, under the existing DB-wide + channel guards.
    internal async Task<ProducerIdentity?> BindDiagnosticRunAsync(CancellationToken ct)
    {
        var scope = _diagnosticScope;
        if (scope == null || scope.GatewayId <= 0) return null;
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
        }
        cmd.Parameters.AddWithValue("@server", producer.ServerId.ToString("N"));
        cmd.Parameters.AddWithValue("@epoch", producer.InstanceEpoch);
        cmd.Parameters.AddWithValue("@instance", producer.InstanceId.ToString("N"));
        // Do not reuse an epoch that has previously produced recovery records,
        // even if no diagnostic run row exists for that historical writer.
        cmd.CommandText = @"SELECT
            (SELECT COUNT(*) FROM gateway_recovery WHERE server_id=@server AND instance_epoch>=@epoch) +
            (SELECT COUNT(*) FROM gateway_diagnostic_run WHERE server_id=@server AND instance_epoch>=@epoch)";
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
        AddDiagnosticScope(cmd, scope);
        cmd.CommandText = @"SELECT d.instance_id FROM gateway_diagnostic_run d
            JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
              AND s.group_id=d.group_id AND s.channel_id=d.channel_id AND s.gateway_id=d.gateway_id
            WHERE d.server_id=@server AND d.instance_epoch=@epoch AND d.instance_id=@instance
              AND d.group_id=@scopeGroup AND d.channel_id=@scopeChannel AND d.gateway_id=@scopeGateway FOR UPDATE";
        return string.Equals(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string,
            identity.InstanceId.ToString("N"), StringComparison.Ordinal);
    }
#endif
}
