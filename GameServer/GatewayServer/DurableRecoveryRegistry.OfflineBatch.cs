using System;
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
    // Isolated offline coordinator only. No production/startup caller.
    // External assertion is not proof: all old writers and outstanding requests
    // must be fenced independently, including Redis primary failover.
    internal async Task<bool> RecoverExposedBatchOfflineAsync(ProducerIdentity current,
        uint world, IRedisCommandSender redis, bool externalFenceConfirmed, CancellationToken ct)
    {
        current.Validate();
        if (!externalFenceConfirmed || world == 0 || redis == null) return false;
#if USE_MYSQL
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var token = budget.Token;
        if (!await IsCurrentAsync(current, token).ConfigureAwait(false)) return false;
        var candidates = new List<RecoveryIdentity>();
        await using (var db = new MySqlConnection(_connectionString))
        {
            await db.OpenAsync(token).ConfigureAwait(false);
            await using var cmd = db.CreateCommand();
            cmd.CommandTimeout = 5;
            cmd.CommandText = @"SELECT recovery_id,instance_epoch,instance_id,subject_id,owner_id
FROM gateway_recovery WHERE server_id=@server AND instance_epoch<@epoch AND world_id=@world
AND kind=1 AND recovery_phase=0 AND account_exposure=1
ORDER BY instance_epoch,recovery_id LIMIT 129";
            cmd.Parameters.AddWithValue("@server", current.ServerId.ToString("N"));
            cmd.Parameters.AddWithValue("@epoch", current.InstanceEpoch);
            cmd.Parameters.AddWithValue("@world", world);
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id) ||
                    !Guid.TryParseExact(reader.GetString(2), "N", out var instance) ||
                    !Guid.TryParseExact(reader.GetString(4), "N", out var owner)) return false;
                var candidate = new RecoveryIdentity(id, current.ServerId, reader.GetUInt64(1), instance,
                    RecoveryKind.AccountRelease, reader.GetUInt64(3), owner, world, 0, Guid.Empty, 0, Guid.Empty);
                if (!candidate.IsValid || id != owner || instance == current.InstanceId) return false;
                candidates.Add(candidate);
                if (candidates.Count > 128) return false;
            }
        }
        // Inventory is not authorization. Every release rechecks exact identity,
        // producer lock, SQL owner, history and Redis within its own transaction.
        foreach (var candidate in candidates)
            if (!await ReleaseExposedAccountOfflineAsync(current, candidate, world, redis,
                externalFenceConfirmed, token).ConfigureAwait(false)) return false;
        // A failed batch may have committed a prefix. Existing phase-1 replay
        // handles that prefix on retry; never undo a committed release.
        return await ReplayReleasedAccountsAsync(current, world, redis, token).ConfigureAwait(false);
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
