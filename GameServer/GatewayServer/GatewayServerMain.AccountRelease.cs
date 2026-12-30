using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Soft admission backpressure, never discard a proven release obligation.
    private const int AccountReleaseHighWater = 4096;
    private sealed class PendingAccountRelease
    {
        internal readonly WorldAccountClaims Claims;
        internal readonly ulong Account;
        internal readonly Guid Owner;
        internal RecoveryIdentity? Evidence;
        internal int Attempts, Running;
        internal long Next;
        internal PendingAccountRelease(WorldAccountClaims claims, ulong account, Guid owner)
        { Claims = claims; Account = account; Owner = owner; }
    }
    private readonly ConcurrentDictionary<Guid, PendingAccountRelease> _pendingAccountReleases = new();
    private int _accountReleaseRunning;
    private readonly ConcurrentQueue<PendingAccountRelease> _accountReleaseQueue = new();

    private void QueueAccountRelease(ulong account, Guid owner)
    {
        var claims = _worldAccountClaims;
        if (claims == null || account == 0 || owner == Guid.Empty) return;
        var item = new PendingAccountRelease(claims, account, owner);
        var producer = _accountRecoveryProducer;
        if (producer != null)
            item.Evidence = new RecoveryIdentity(owner, producer.ServerId, producer.InstanceEpoch,
                producer.InstanceId, RecoveryKind.AccountRelease, account, owner,
                _accountRecoveryWorld, 0, Guid.Empty, 0, Guid.Empty);
        if (_pendingAccountReleases.TryAdd(owner, item))
            _accountReleaseQueue.Enqueue(item);
    }

    // Called by the single maintenance thread, including legacy admission mode.
    private void RetryAccountReleases(bool duringShutdown = false)
    {
        // Only Stop's bounded drain calls this after stopping admission.
        if (Volatile.Read(ref _stopping) != 0 && !duringShutdown) return;
        long now = Environment.TickCount64;
        int budget = Math.Min(128, _accountReleaseQueue.Count);
        while (budget-- > 0 && (duringShutdown || Volatile.Read(ref _stopping) == 0) && Volatile.Read(ref _accountReleaseRunning) < 4 &&
               _accountReleaseQueue.TryDequeue(out var item))
        {
            if (!_pendingAccountReleases.TryGetValue(item.Owner, out var current) || !ReferenceEquals(current, item)) continue;
            if (now < Volatile.Read(ref item.Next))
            {
                _accountReleaseQueue.Enqueue(item);
                continue;
            }
            if (Interlocked.CompareExchange(ref item.Running, 1, 0) != 0) continue;
            Interlocked.Increment(ref _accountReleaseRunning);
            Interlocked.Increment(ref _accountRecoveryStarted);
            _ = Task.Run(() => RunAccountReleaseAsync(item));
        }
    }

    private async Task RunAccountReleaseAsync(PendingAccountRelease item)
    {
        try
        {
            if (item.Evidence != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                if (_accountRecoveryRegistry == null || _accountRecoveryProducer == null ||
                    (!TopologyRuntime.GroupClaimDiagnosticEnabled &&
                     !await _accountRecoveryRegistry.RecordAsync(_accountRecoveryProducer, item.Evidence, timeout.Token).ConfigureAwait(false)))
                    return;
                if (!item.Claims.TryGetReleaseToken(item.Account, item.Owner, out var token) ||
                    !await _accountRecoveryRegistry.UpdateAccountProofAsync(_accountRecoveryProducer, item.Evidence, token, false, timeout.Token).ConfigureAwait(false))
                    return;
                if (!await _accountRecoveryRegistry.ReleaseAccountSqlAsync(_accountRecoveryProducer, item.Evidence, timeout.Token, token).ConfigureAwait(false))
                    return;
                if (!await item.Claims.VerifyRedisReleaseAsync(item.Account, item.Owner).ConfigureAwait(false))
                    return;
                using var completionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                if (!await _accountRecoveryRegistry.UpdateAccountProofAsync(_accountRecoveryProducer, item.Evidence, token, true, completionTimeout.Token).ConfigureAwait(false))
                    return;
                item.Claims.RetireVerifiedRedisRelease(item.Owner);
            }
            else if (TopologyRuntime.GroupClaimDiagnosticEnabled ||
                !await item.Claims.ReleaseAsync(item.Account, item.Owner).ConfigureAwait(false)) return;
            ((ICollection<KeyValuePair<Guid, PendingAccountRelease>>)_pendingAccountReleases).Remove(new(item.Owner, item));
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("gw.account-release", 5000, "[Gateway] account release retry failed: {0}", ex.GetType().Name);
        }
        finally
        {
            item.Attempts = Math.Min(item.Attempts + 1, 5);
            Volatile.Write(ref item.Next, Environment.TickCount64 + Math.Min(60000, 2000 << item.Attempts));
            Volatile.Write(ref item.Running, 0);
            if (_pendingAccountReleases.TryGetValue(item.Owner, out var current) && ReferenceEquals(current, item))
            {
                Interlocked.Increment(ref _accountRecoveryRetried);
                _accountReleaseQueue.Enqueue(item);
            }
            else Interlocked.Increment(ref _accountRecoveryRetired);
            Interlocked.Decrement(ref _accountReleaseRunning);
        }
    }
}
