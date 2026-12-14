using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Redis;

public enum ZoneReservationObservation
{
    Unavailable = 0, GenerationMissing = 1, GenerationMismatch = 2,
    UnknownReservation = 3, Pending = 4, ActiveUnclaimed = 5,
    ActiveClaimed = 6, SeenInactive = 7, ClaimTombstone = 8, Inconsistent = 9
}

public enum ZoneAdmissionResult { Granted, Rejected, Unavailable }

// Standalone primitive. Only a trusted Zone lifecycle coordinator may initialize
// a fresh generation. Never initialize a live generation after Redis data loss.
public sealed class RedisZoneAdmissionManager
{
    private readonly IRedisCommandSender _sender;
    private readonly string[] _keys;
    private readonly string _generation;
    private static readonly RedisScript Script = new RedisScript("""
        local op, gen, id, arg = ARGV[1], ARGV[2], ARGV[3], ARGV[4]
        local current = redis.call('HGET', KEYS[1], 'generation')
        if op == 'init' then
            if current then
                if current == gen and redis.call('HGET', KEYS[1], 'capacity') == arg then return 1 end
                return 0
            end
            if redis.call('EXISTS', KEYS[1], KEYS[2], KEYS[3], KEYS[4]) ~= 0 then return 0 end
            redis.call('HSET', KEYS[1], 'generation', gen, 'capacity', arg)
            return 1
        end
        if current ~= gen then return 0 end
        -- Claim is deliberately one-shot, including retries after an uncertain response.
        if op == 'claim' then
            if redis.call('SISMEMBER', KEYS[3], id) ~= 1 then return 0 end
            return redis.call('HSETNX', KEYS[1], 'claim:' .. id, arg)
        end
        if op == 'verify_claim' then
            if redis.call('SISMEMBER', KEYS[3], id) ~= 1 then return 0 end
            if redis.call('HGET', KEYS[1], 'claim:' .. id) == arg then return 1 end
            return 0
        end
        if op == 'verify' then
            return redis.call('SISMEMBER', KEYS[3], id)
        end
        local capacity = tonumber(redis.call('HGET', KEYS[1], 'capacity'))
        if not capacity then return 0 end
        local t = redis.call('TIME')
        local now = tonumber(t[1])*1000 + math.floor(tonumber(t[2])/1000)
        redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', now)
        local active = redis.call('SISMEMBER', KEYS[3], id)
        local pending = redis.call('ZSCORE', KEYS[2], id)
        local seen = redis.call('SISMEMBER', KEYS[4], id)
        if op == 'reserve' then
            if active == 1 or pending then return 1 end
            if seen == 1 then return 0 end
            if redis.call('ZCARD', KEYS[2]) + redis.call('SCARD', KEYS[3]) >= capacity then return 0 end
            redis.call('SADD', KEYS[4], id)
            redis.call('ZADD', KEYS[2], now + tonumber(arg), id)
            return 1
        elseif op == 'commit' then
            if active == 1 then return 1 end
            if not pending then return 0 end
            redis.call('SADD', KEYS[3], id)
            redis.call('ZREM', KEYS[2], id)
            return 1
        elseif op == 'cancel' then
            if active == 1 then return 0 end
            redis.call('SADD', KEYS[4], id)
            redis.call('ZREM', KEYS[2], id)
            return 1
        elseif op == 'release' or op == 'release_removed' then
            if pending then return 0 end
            local claim = redis.call('HGET', KEYS[1], 'claim:' .. id)
            if op == 'release' then
                -- Atomic with claim: an unclaimed reservation may be retired,
                -- but an activation winner cannot be released by this path.
                if claim then return 0 end
            else
                -- Trusted Zone removal path only. Identity is not proof of removal.
                if not claim or claim ~= arg then return 0 end
            end
            redis.call('SADD', KEYS[4], id)
            redis.call('SREM', KEYS[3], id)
            return 1
        end
        return 0
        """);

    // Observation only: no expiry cleanup, initialization or release.
    private static readonly RedisScript ObserveScript = new RedisScript("""
        local gen = redis.call('HGET', KEYS[1], 'generation')
        if not gen then return 1 end
        if gen ~= ARGV[1] then return 2 end
        local id = ARGV[2]
        local pending = redis.call('ZSCORE', KEYS[2], id)
        local active = redis.call('SISMEMBER', KEYS[3], id) == 1
        local seen = redis.call('SISMEMBER', KEYS[4], id) == 1
        local claim = redis.call('HGET', KEYS[1], 'claim:' .. id)
        if (pending and (active or claim)) or ((pending or active or claim) and not seen) then return 9 end
        if pending then return 4 end
        if active then if claim then return 6 else return 5 end end
        if claim then
            -- Compare decimal strings, never Lua doubles (uint64 precision).
            if ARGV[3] and ARGV[3] ~= '' then
                local session, character = string.match(claim, '^([1-9][0-9]*):([1-9][0-9]*)$')
                if not session or character ~= ARGV[3] or (ARGV[4] ~= '' and session ~= ARGV[4]) or #session > 20 or
                    (#session == 20 and session > '18446744073709551615') then return 9 end
            end
            return 8
        end
        if seen then return 7 end
        return 3
        """);

    public Task<ZoneReservationObservation> ObserveReservationAsync(Guid id, CancellationToken ct = default)
        => ObserveReservationCoreAsync(id, null, null, ct);

    // Character-correlated tombstone observation; session identity is not persisted in SQL.
    public Task<ZoneReservationObservation> ObserveReservationForCharacterAsync(Guid id, ulong character, CancellationToken ct = default)
    {
        if (character == 0) throw new ArgumentException("Character ID required.", nameof(character));
        return ObserveReservationCoreAsync(id, character.ToString(CultureInfo.InvariantCulture), null, ct);
    }

    public Task<ZoneReservationObservation> ObserveReservationForSessionAsync(Guid id, ulong session, ulong character, CancellationToken ct = default)
    {
        if (session == 0 || character == 0) throw new ArgumentException("Session and character required.");
        return ObserveReservationCoreAsync(id, character.ToString(CultureInfo.InvariantCulture), session.ToString(CultureInfo.InvariantCulture), ct);
    }

    private async Task<ZoneReservationObservation> ObserveReservationCoreAsync(Guid id, string? character, string? session, CancellationToken ct)
    {
        if (id == Guid.Empty) throw new ArgumentException("Reservation ID required.", nameof(id));
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(3000);
        try
        {
            var result = await ObserveScript.RunAsync(_sender, _keys, new[] { _generation, id.ToString("N"), character ?? "", session ?? "" },
                () => !deadline.IsCancellationRequested).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (deadline.IsCancellationRequested || result.Type != RedisType.Integer || result.Int64Val < 1 || result.Int64Val > 9)
                return ZoneReservationObservation.Unavailable;
            return (ZoneReservationObservation)result.Int64Val;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return ZoneReservationObservation.Unavailable; }
    }

    public RedisZoneAdmissionManager(IRedisCommandSender sender, uint worldId, uint zoneId, Guid generation, string keyPrefix = "mmorpg:admission:")
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        if (keyPrefix == null) throw new ArgumentNullException(nameof(keyPrefix));
        if (worldId == 0 || zoneId == 0 || generation == Guid.Empty) throw new ArgumentException("Invalid zone identity.");
        _generation = generation.ToString("N");
        string prefix = keyPrefix + FormattableString.Invariant($"{{{worldId}:{zoneId}}}:");
        _keys = new[] { prefix + "meta", prefix + "pending", prefix + "active", prefix + "seen" };
    }

    public Task<ZoneAdmissionResult> InitializeEmptyAsync(int capacity, CancellationToken ct = default)
    {
        if (capacity <= 0 || capacity > 100000) throw new ArgumentOutOfRangeException(nameof(capacity));
        return ExecuteAsync("init", Guid.Empty, capacity, ct);
    }
    public Task<ZoneAdmissionResult> ReserveAsync(Guid id, int ttlMs = 30000, CancellationToken ct = default)
    {
        if (ttlMs < 10000 || ttlMs > 120000) throw new ArgumentOutOfRangeException(nameof(ttlMs));
        return ExecuteAsync("reserve", id, ttlMs, ct);
    }
    public Task<ZoneAdmissionResult> CommitAsync(Guid id, CancellationToken ct = default) => ExecuteAsync("commit", id, 0, ct);
    // Read-only check; not an activation fence or proof of character identity.
    public Task<ZoneAdmissionResult> VerifyCommittedAsync(Guid id, CancellationToken ct = default) => ExecuteAsync("verify", id, 0, ct);
    // Trusted Zone only. A successful claim is not a removal fence.
    public Task<ZoneAdmissionResult> ClaimActivationAsync(Guid id, ulong sessionId, ulong charId, CancellationToken ct = default)
    {
        if (sessionId == 0 || charId == 0) throw new ArgumentException("Invalid activation identity.");
        return ExecuteAsync("claim", id, 0, ct, FormattableString.Invariant($"{sessionId}:{charId}"));
    }
    // Read-only recovery: never authorizes a new activation.
    public Task<ZoneAdmissionResult> VerifyClaimAsync(Guid id, ulong sessionId, ulong charId, CancellationToken ct = default)
    {
        if (sessionId == 0 || charId == 0) throw new ArgumentException("Invalid claim identity.");
        return ExecuteAsync("verify_claim", id, 0, ct, FormattableString.Invariant($"{sessionId}:{charId}"));
    }
    public Task<ZoneAdmissionResult> CancelAsync(Guid id, CancellationToken ct = default) => ExecuteAsync("cancel", id, 0, ct);
    // Retire an unclaimed reservation only; atomic against ClaimActivationAsync.
    public Task<ZoneAdmissionResult> ReleaseAsync(Guid id, CancellationToken ct = default) => ExecuteAsync("release", id, 0, ct);

    // Trusted Zone only, after removal AND fencing queued activation on its control queue.
    // Retain the claim tombstone for idempotent retries and replay protection.
    public Task<ZoneAdmissionResult> ReleaseRemovedAsync(Guid id, ulong sessionId, ulong charId, CancellationToken ct = default)
    {
        if (sessionId == 0 || charId == 0) throw new ArgumentException("Invalid removal identity.");
        return ExecuteAsync("release_removed", id, 0, ct, FormattableString.Invariant($"{sessionId}:{charId}"));
    }

    private async Task<ZoneAdmissionResult> ExecuteAsync(string op, Guid id, int arg, CancellationToken ct, string? identity = null)
    {
        if (op != "init" && id == Guid.Empty) throw new ArgumentException("Reservation ID required.", nameof(id));
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(3000);
        try
        {
            var result = await Script.RunAsync(_sender, _keys,
                new[] { op, _generation, id.ToString("N"), identity ?? arg.ToString(CultureInfo.InvariantCulture) },
                () => !deadline.IsCancellationRequested).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (deadline.IsCancellationRequested || result.Type != RedisType.Integer) return ZoneAdmissionResult.Unavailable;
            return result.Int64Val == 1 ? ZoneAdmissionResult.Granted : result.Int64Val == 0 ? ZoneAdmissionResult.Rejected : ZoneAdmissionResult.Unavailable;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return ZoneAdmissionResult.Unavailable; }
    }
}
