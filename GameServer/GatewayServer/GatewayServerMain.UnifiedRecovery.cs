using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private sealed class UnifiedRecovery
    {
        internal readonly AdmissionOwnershipBinding Binding;
        internal bool LocalProof, DurableReleased, RemovalProof, RouteRetired;
        internal long Next;
        internal int Running, Attempts;
        internal UnifiedRecovery(AdmissionOwnershipBinding binding) => Binding = binding;
    }
    private readonly ConcurrentDictionary<Guid, UnifiedRecovery> _unifiedRecovery = new();
    private int _unifiedRecoveryRunning;
    private readonly ConcurrentQueue<UnifiedRecovery> _unifiedRecoveryQueue = new();
    private bool _earlyRecoveryFirst;
    private IEnumerator<KeyValuePair<ulong, UnifiedPending>>? _detachedDiscovery;
    private const int RecoveryScanBudget = 128;

    // Explicit failed-entry handoff only: caller must permanently stop entry/save producers.
    // Never infer cancellation authority from a timeout or disconnect alone.
    private bool QueueUnifiedCancellation(AdmissionOwnershipBinding binding)
    {
        var client = binding.Owned.AccountClient;
        if (client == null) return false;
        lock (client.ZoneLock)
        {
            if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer ||
                client.IsEnterConfirmed || !binding.Admission.IsUnified ||
                !_unifiedEntries.TryGetValue(binding.Character, out var pending) ||
                !ReferenceEquals(pending.Binding, binding)) return false;
            binding.Admission.RequestLeaveRetry();
            var item = new UnifiedRecovery(binding);
            if (!_unifiedRecovery.TryAdd(binding.ReservationId, item)) return false;
            _unifiedRecoveryQueue.Enqueue(item);
            return true;
        }
    }

    private void RetryUnifiedCancellations(long now)
    {
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer || Volatile.Read(ref _stopping) != 0) return;

        // Detached, unconfirmed entries may have never activated. Ask Zone for
        // cancellation proof; an activated entry cannot produce that proof.
        _detachedDiscovery ??= _unifiedEntries.GetEnumerator();
        for (int scanned = 0; scanned < RecoveryScanBudget; scanned++)
        {
            if (!_detachedDiscovery.MoveNext())
            {
                _detachedDiscovery.Dispose();
                _detachedDiscovery = null;
                break;
            }
            var pending = _detachedDiscovery.Current.Value;
            var binding = pending.Binding;
            var client = binding.Owned.AccountClient;
            if (client == null || !binding.Admission.LeaveRequested) continue;
            lock (client.ZoneLock)
            lock (_travelLock)
            {
                if (!_unifiedEntries.TryGetValue(binding.Character, out var current) ||
                    !ReferenceEquals(current, pending) || client.ZoneId != 0 || client.IsEnterConfirmed ||
                    client.CharId != binding.Character || client.ClientSessionId != binding.SessionId ||
                    !_savePending.ContainsKey(binding.Character) ||
                    !_finalSources.TryGetValue(binding.Character, out var source) ||
                    !ReferenceEquals(source, binding.Owned.Session) ||
                    _unifiedFinalInFlight.Contains(binding.ReservationId) ||
                    _unifiedFinalReleased.ContainsKey(binding.ReservationId)) continue;
                pending.Result.TrySetResult(false);
                QueueUnifiedCancellation(binding);
            }
        }
        // Alternate first access to the shared worker budget on each maintenance tick.
        _earlyRecoveryFirst = !_earlyRecoveryFirst;
        if (_earlyRecoveryFirst) RetryEarlyUnifiedRestores(now);
        RetryQueuedUnifiedRecovery(now);
        if (!_earlyRecoveryFirst) RetryEarlyUnifiedRestores(now);
    }

    private void RetryQueuedUnifiedRecovery(long now)
    {
        int budget = Math.Min(RecoveryScanBudget, _unifiedRecoveryQueue.Count);
        while (budget-- > 0 && Volatile.Read(ref _stopping) == 0 && Volatile.Read(ref _unifiedRecoveryRunning) < 4 &&
               _unifiedRecoveryQueue.TryDequeue(out var item))
        {
            if (!_unifiedRecovery.TryGetValue(item.Binding.ReservationId, out var current) ||
                !ReferenceEquals(current, item)) continue;
            if (now < Volatile.Read(ref item.Next))
            {
                _unifiedRecoveryQueue.Enqueue(item);
                continue;
            }
            if (Interlocked.CompareExchange(ref item.Running, 1, 0) != 0) continue;
            Interlocked.Increment(ref _unifiedRecoveryRunning);
            Interlocked.Increment(ref _unifiedRecoveryStarted);
            _ = RunUnifiedRecoveryAsync(item);
        }
    }

    private async Task RunUnifiedRecoveryAsync(UnifiedRecovery item)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var client = item.Binding.Owned.AccountClient;
            if (client == null || client.IsEnterConfirmed) return;
            // A proven cancellation can have already removed its entry during partial retirement.
            // Keep retrying while its exact character barrier survives.
            if ((!item.RemovalProof &&
                 (!_unifiedEntries.TryGetValue(item.Binding.Character, out var pending) ||
                  !ReferenceEquals(pending.Binding, item.Binding))) ||
                (item.RemovalProof &&
                 (!_admissionCharacters.TryGetValue(item.Binding.Character, out var barrier) ||
                  !ReferenceEquals(barrier, item.Binding.Admission))))
            {
                ((ICollection<KeyValuePair<Guid, UnifiedRecovery>>)_unifiedRecovery).Remove(new(item.Binding.ReservationId, item));
                return;
            }
            if (await CompleteUnifiedCancellationAsync(item.Binding, timeout.Token, item).ConfigureAwait(false))
                ((ICollection<KeyValuePair<Guid, UnifiedRecovery>>)_unifiedRecovery).Remove(new(item.Binding.ReservationId, item));
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("gw.unified-recovery", 5000, "[Gateway] unified recovery failed: {0}", ex.GetType().Name);
        }
        finally
        {
            item.Attempts = Math.Min(item.Attempts + 1, 5);
            Volatile.Write(ref item.Next, Environment.TickCount64 + Math.Min(60000, 2000 << item.Attempts));
            Volatile.Write(ref item.Running, 0);
            if (_unifiedRecovery.TryGetValue(item.Binding.ReservationId, out var current) &&
                ReferenceEquals(current, item))
            {
                Interlocked.Increment(ref _unifiedRecoveryRetried);
                _unifiedRecoveryQueue.Enqueue(item);
            }
            else Interlocked.Increment(ref _unifiedRecoveryRetired);
            Interlocked.Decrement(ref _unifiedRecoveryRunning);
        }
    }
}
