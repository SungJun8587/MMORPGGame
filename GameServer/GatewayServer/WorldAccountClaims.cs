using System;
using System.Threading.Tasks;
using System.Threading;
using Game.Persistence;
using Core.Util;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

// Account IDs are scoped to the world database, not to the entire installation.
internal sealed class WorldAccountClaims
{
    private readonly string _connectionString;
    private readonly RedisAccountSessionManager? _redis;
    public WorldAccountClaims(string connectionString, RedisAccountSessionManager? redis = null)
    { _connectionString = connectionString; _redis = redis; }

    private DurableRecoveryRegistry? _acquisitionRegistry;
    private ProducerIdentity? _acquisitionProducer;
    private uint _acquisitionWorld;
    private bool _trackedWriter;

    internal void ConfigureAcquisitionRecording(DurableRecoveryRegistry registry, ProducerIdentity producer, uint world, bool trackedWriter = false)
    { _acquisitionRegistry = registry; _acquisitionProducer = producer; _acquisitionWorld = world; _trackedWriter = trackedWriter; }

    internal bool IsAdmissionValid(ulong accountId, Guid owner) =>
        accountId != 0 && owner != Guid.Empty &&
        (_redis == null || _redis.IsAdmissionValid(accountId, owner));

    // A committed SQL claim must remain in place if its lease becomes uncertain.
    private bool ConfirmAdmission(ulong accountId, Guid owner)
    {
        if (IsAdmissionValid(accountId, owner)) return true;
        LogManager.Error("[WorldAccountClaims] committed claim has no valid admission lease; offline reconciliation required.");
        return false;
    }

    public async Task<bool> TryClaimAsync(ulong accountId, Guid owner)
    {
        if (accountId == 0 || owner == Guid.Empty) return false;
        if (_redis != null && !await _redis.TryAcquireAsync(accountId, owner).ConfigureAwait(false)) return false;
        if (_acquisitionRegistry != null && _acquisitionProducer != null)
        {
            // Do not release Redis on an uncertain SQL commit. Retain the supervisor
            // and fail closed; the operator must reconcile the durable claim offline.
            bool definiteFailure = false;
            try
            {
                if (!IsAdmissionValid(accountId, owner) || !TryGetReleaseToken(accountId, owner, out var token))
                {
                    definiteFailure = true; // SQL has not been attempted.
                    return false;
                }
                var producer = _acquisitionProducer;
                var identity = new RecoveryIdentity(owner, producer.ServerId, producer.InstanceEpoch,
                    producer.InstanceId, RecoveryKind.AccountRelease, accountId, owner,
                    _acquisitionWorld, 0, Guid.Empty, 0, Guid.Empty);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                bool success = await _acquisitionRegistry.ClaimAccountWithEvidenceAsync(producer, identity, token, timeout.Token, _trackedWriter).ConfigureAwait(false);
                definiteFailure = !success;
                return success && ConfirmAdmission(accountId, owner);
            }
            catch (Exception ex)
            {
                LogManager.Error("[WorldAccountClaims] acquisition outcome uncertain; offline reconciliation required: {0}", ex.GetType().Name);
                return false;
            }
            finally
            {
                if (definiteFailure && _redis != null) await _redis.ReleaseAsync(owner).ConfigureAwait(false);
            }
        }
        bool definiteRejection = false;
        try
        {
            if (!IsAdmissionValid(accountId, owner))
            {
                definiteRejection = true; // SQL has not been attempted.
                return false;
            }
            bool claimed = await TryClaimDurableAsync(accountId, owner).ConfigureAwait(false);
            definiteRejection = !claimed;
            return claimed && ConfirmAdmission(accountId, owner);
        }
        catch (Exception ex)
        {
            // SQL may have committed despite a lost reply. Keep any Redis supervisor;
            // neither a timeout nor a failed response authorizes release.
            LogManager.Error("[WorldAccountClaims] durable acquisition uncertain; offline review required: {0}", ex.GetType().Name);
            return false;
        }
        finally { if (definiteRejection && _redis != null) await _redis.ReleaseAsync(owner).ConfigureAwait(false); }
    }

    public async Task<bool> ReleaseAsync(ulong accountId, Guid owner)
    {
        // An uncertain SQL outcome is not permission to relinquish the Redis lease.
        if (!await ReleaseDurableAsync(accountId, owner).ConfigureAwait(false)) return false;
        if (_redis == null) return true;
        if (!await _redis.VerifyReleaseAsync(accountId, owner).ConfigureAwait(false)) return false;
        _redis.RetireVerifiedRelease(owner);
        return true;
    }

    // Best effort only: Redis token is not persisted and TTL fallback is not proof.
    internal async Task ReleaseRedisAfterSqlAsync(Guid owner)
    {
        if (_redis != null) await _redis.ReleaseAsync(owner).ConfigureAwait(false);
    }

    internal bool TryGetReleaseToken(ulong accountId, Guid owner, out string token)
    {
        token = string.Empty; // Explicit SQL-only mode; NULL in DB means unknown.
        return _redis == null || _redis.TryGetReleaseToken(accountId, owner, out token);
    }

    internal Task<bool> VerifyRedisReleaseAsync(ulong accountId, Guid owner) =>
        _redis == null ? Task.FromResult(true) : _redis.VerifyReleaseAsync(accountId, owner);

    internal void RetireVerifiedRedisRelease(Guid owner) => _redis?.RetireVerifiedRelease(owner);

    private async Task<bool> TryClaimDurableAsync(ulong accountId, Guid owner)
    {
#if USE_MYSQL
        try
        {
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 5;
            command.CommandText = "INSERT INTO world_account_session (account_id, owner_id) VALUES (@account, @owner)";
            command.Parameters.AddWithValue("@account", accountId);
            command.Parameters.AddWithValue("@owner", owner.ToString("N"));
            return await command.ExecuteNonQueryAsync().ConfigureAwait(false) == 1;
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
#endif
        throw new InvalidOperationException("World account claims require MySQL.");
    }

    private async Task<bool> ReleaseDurableAsync(ulong accountId, Guid owner)
    {
#if USE_MYSQL
        try
        {
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 5;
            command.CommandText = "DELETE FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            command.Parameters.AddWithValue("@account", accountId);
            command.Parameters.AddWithValue("@owner", owner.ToString("N"));
            int affected = await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            if (affected == 1) return true;
            if (affected != 0) return false;
            // A lost DELETE reply is safe to retry. Verify only the old owner.
            command.CommandText = "SELECT COUNT(*) FROM world_account_session WHERE account_id=@account AND owner_id=@owner";
            var remaining = await command.ExecuteScalarAsync().ConfigureAwait(false);
            return remaining != null && remaining != DBNull.Value && Convert.ToInt64(remaining) == 0;
        }
        catch (Exception ex)
        {
            LogManager.Error("[WorldAccountClaims] release failed account={0}: {1}", accountId, ex.GetType().Name);
            return false;
        }
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
