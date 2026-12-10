using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private readonly ConcurrentQueue<EarlyUnifiedRestore> _earlyRecoveryQueue = new();

    // Publish once, only after the producer has requested leave.
    private void QueueFailedEarlyRestore(EarlyUnifiedRestore early)
    {
        if (Interlocked.Exchange(ref early.Failed, 1) == 0)
            _earlyRecoveryQueue.Enqueue(early);
    }

    private void RetryEarlyUnifiedRestores(long now)
    {
        int budget = Math.Min(RecoveryScanBudget, _earlyRecoveryQueue.Count);
        while (budget-- > 0 && Volatile.Read(ref _stopping) == 0 && Volatile.Read(ref _unifiedRecoveryRunning) < 4 &&
               _earlyRecoveryQueue.TryDequeue(out var early))
        {
            if (!_earlyUnifiedRestores.TryGetValue(early.Admission.ReservationId, out var current) ||
                !ReferenceEquals(current, early)) continue;
            if (now < Volatile.Read(ref early.Next))
            {
                _earlyRecoveryQueue.Enqueue(early);
                continue;
            }
            if (Interlocked.CompareExchange(ref early.Running, 1, 0) != 0) continue;
            Interlocked.Increment(ref _unifiedRecoveryRunning);
            Interlocked.Increment(ref _earlyRecoveryStarted);
            _ = RecoverEarlyUnifiedRestoreAsync(early);
        }
    }

    private async Task RecoverEarlyUnifiedRestoreAsync(EarlyUnifiedRestore early)
    {
        var admission = early.Admission;
        var reserved = early.Reserved;
        var client = early.Client;
        var id = admission.ReservationId;
        var store = _store;
        bool Current() => store != null && ReferenceEquals(store, _store) && !store.IsFaulted &&
            Volatile.Read(ref early.Failed) != 0 && admission.LeaveRequested &&
            !client.IsEnterConfirmed && client.ZoneId == 0 &&
            !_ownedExchanges.ContainsKey(reserved.CharId) && !_unifiedEntries.ContainsKey(reserved.CharId) &&
            !_savePending.ContainsKey(reserved.CharId) && !_finalSources.ContainsKey(reserved.CharId) &&
            _earlyUnifiedRestores.TryGetValue(id, out var e) && ReferenceEquals(e, early) &&
            (_admissionBindings.TryGetValue(id, out var a) ? ReferenceEquals(a, admission) : early.RemovalProof) &&
            _admissionCharacters.TryGetValue(reserved.CharId, out var c) && ReferenceEquals(c, admission);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            if (!Current()) return;
            if (!early.RemovalProof)
            {
                bool sent = Volatile.Read(ref early.SendAttempted) != 0;
                var request = new ZoneOwnedCancel { CharId = reserved.CharId, ClientSessionId = client.ClientSessionId,
                    OwnershipEpoch = reserved.OwnershipEpoch, TransferId = reserved.TransferId };
                if (sent && !early.LocalProof)
                {
                    if (!await RequestUnifiedLocalCancellationAsync(early.Source, admission, request, ct).ConfigureAwait(false)) return;
                    early.LocalProof = true;
                }
                if (!Current()) return;
                bool released = sent ? await store!.ReleaseCancelledOwnershipAsync(reserved, ct).ConfigureAwait(false) :
                    await store!.ReleaseUndispatchedOwnershipAsync(reserved, ct).ConfigureAwait(false);
                if (!released || !Current() || await store!.LoadOwnershipForAdmissionAsync(reserved.CharId, ct).ConfigureAwait(false) !=
                    (reserved with { Phase = PlayerOwnershipPhase.Released }) || !Current()) return;
                if (await admission.ReleaseUnifiedCancelledAsync(ct).ConfigureAwait(false) != ZoneAdmissionResult.Granted) return;
                // A sent restore must also retire its exact Zone reservation tombstone.
                if (!Current()) return;
                if (sent && (!await RequestUnifiedLocalCancellationAsync(early.Source, admission, request, ct, durable: true)
                    .ConfigureAwait(false) || !Current())) return;
                if (!await PersistZoneCancellationAsync(admission, reserved, ct).ConfigureAwait(false) || !Current()) return;
                early.RemovalProof = true;
            }
            lock (client.ZoneLock)
            lock (_travelLock)
            {
                if (!Current() || !admission.IsClosed || !_ownedBindings.RemoveCancelled(early.Source, reserved)) return;
                if (_admissionBindings.TryGetValue(id, out var indexed) &&
                    (!ReferenceEquals(indexed, admission) || !_admissionBindings.TryRemove(new KeyValuePair<Guid, ZoneAdmissionBinding>(id, admission)))) return;
                if (!_admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(reserved.CharId, admission))) return;
                _earlyUnifiedRestores.TryRemove(new KeyValuePair<Guid, EarlyUnifiedRestore>(id, early));
            }
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("gw.early-unified-recovery", 5000, "[Gateway] early recovery failed: {0}", ex.GetType().Name);
        }
        finally
        {
            early.Attempts = Math.Min(early.Attempts + 1, 5);
            Volatile.Write(ref early.Next, Environment.TickCount64 + Math.Min(60000, 2000 << early.Attempts));
            Volatile.Write(ref early.Running, 0);
            if (_earlyUnifiedRestores.TryGetValue(id, out var current) &&
                ReferenceEquals(current, early))
            {
                Interlocked.Increment(ref _earlyRecoveryRetried);
                _earlyRecoveryQueue.Enqueue(early);
            }
            else Interlocked.Increment(ref _earlyRecoveryRetired);
            Interlocked.Decrement(ref _unifiedRecoveryRunning);
        }
    }
}
