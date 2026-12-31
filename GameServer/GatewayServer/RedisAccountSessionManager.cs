using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;

namespace Game.GatewayServer;

// Transitional: durable account claims remain authoritative. Never auto-reclaim them.
internal sealed class RedisAccountSessionManager
{
    private readonly IRedisCommandSender _redis;
    private readonly uint _world;
    private readonly CancellationToken _shutdown;
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private sealed class Entry
    {
        internal readonly RedisDistributedLease Lease;
        internal int Releasing;
        internal ulong AccountId;
        internal readonly TaskCompletionSource<bool> SupervisorCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Supervisor => SupervisorCompleted.Task;
        internal Entry(RedisDistributedLease lease) => Lease = lease;
    }
    internal RedisAccountSessionManager(IRedisCommandSender redis, uint world, CancellationToken shutdown)
    { _redis = redis; _world = world; _shutdown = shutdown; }

    internal async Task<bool> TryAcquireAsync(ulong accountId, Guid owner)
    {
        if (_shutdown.IsCancellationRequested || accountId == 0 || owner == Guid.Empty) return false;
        var lease = new RedisDistributedLease(_redis, FormattableString.Invariant($"mmorpg:world:{_world}:account:{accountId}:lease"));
        var result = await lease.AcquireAsync().ConfigureAwait(false);
        if (result != RedisLeaseResult.Granted || !lease.IsLocallyValid || _shutdown.IsCancellationRequested)
        {
            await lease.ReleaseAsync().ConfigureAwait(false);
            return false;
        }
        var entry = new Entry(lease) { AccountId = accountId };
        if (!_entries.TryAdd(owner, entry)) { await lease.ReleaseAsync().ConfigureAwait(false); return false; }
        _ = RunSupervisorAsync(entry);
        return true;
    }

    // Publish a stable completion task before the entry becomes visible.
    private async Task RunSupervisorAsync(Entry entry)
    {
        try { await SuperviseAsync(entry).ConfigureAwait(false); }
        finally { entry.SupervisorCompleted.TrySetResult(true); }
    }

    private async Task SuperviseAsync(Entry entry)
    {
        try
        {
            while (!_shutdown.IsCancellationRequested && Volatile.Read(ref entry.Releasing) == 0)
            {
                await Task.Delay(5000, _shutdown).ConfigureAwait(false);
                if (Volatile.Read(ref entry.Releasing) != 0) return;
                if (!entry.Lease.IsLocallyValid || await entry.Lease.RenewAsync(_shutdown).ConfigureAwait(false) != RedisLeaseResult.Granted)
                {
                    if (!_shutdown.IsCancellationRequested && Volatile.Read(ref entry.Releasing) == 0)
                        Environment.FailFast("Redis account lease lost; durable recovery required.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_shutdown.IsCancellationRequested && Volatile.Read(ref entry.Releasing) == 0)
                Environment.FailFast("Redis account lease supervisor failed.", ex);
        }
    }

    // Admission checks must not use the release token as evidence of a live lease.
    internal bool IsAdmissionValid(ulong accountId, Guid owner) =>
        !_shutdown.IsCancellationRequested && accountId != 0 && owner != Guid.Empty &&
        _entries.TryGetValue(owner, out var entry) && entry.AccountId == accountId &&
        Volatile.Read(ref entry.Releasing) == 0 && entry.Lease.IsLocallyValid;

    internal bool TryGetReleaseToken(ulong accountId, Guid owner, out string token)
    {
        token = string.Empty;
        if (!_entries.TryGetValue(owner, out var entry) || entry.AccountId != accountId) return false;
        token = entry.Lease.OwnerToken;
        return true;
    }

    // Live worker only. Keep the exact token on unavailable replies so retries
    // cannot accidentally release a replacement lease. Missing entry is not proof.
    internal async Task<bool> VerifyReleaseAsync(ulong accountId, Guid owner)
    {
        if (!_entries.TryGetValue(owner, out var entry) || entry.AccountId != accountId)
            return false;
        Interlocked.Exchange(ref entry.Releasing, 1);
        await entry.Supervisor.ConfigureAwait(false);
        var result = await entry.Lease.ReleaseAsync().ConfigureAwait(false);
        // Lua returns zero only when the exact token is absent at execution.
        // Keep the entry until the caller retires the durable obligation.
        return result == RedisLeaseResult.Granted || result == RedisLeaseResult.Rejected;
    }

    internal void RetireVerifiedRelease(Guid owner)
    {
        _entries.TryRemove(owner, out _);
    }

    internal async Task ReleaseAsync(Guid owner)
    {
        if (!_entries.TryRemove(owner, out var entry)) return;
        Interlocked.Exchange(ref entry.Releasing, 1);
        await entry.Supervisor.ConfigureAwait(false);
        if (await entry.Lease.ReleaseAsync().ConfigureAwait(false) == RedisLeaseResult.Unavailable)
            LogManager.Warning("[RedisAccountSession] release unavailable; TTL cleanup required.");
    }
}
