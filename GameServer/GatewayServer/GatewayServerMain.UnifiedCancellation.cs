using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Game.ZoneCommon;
using Game.Persistence;
using Core.Redis;
using Core.Util;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private sealed record UnifiedLocalCancel(GatewayZoneSession Source,
        ZoneAdmissionBinding Admission, ZoneOwnedCancel Request, TaskCompletionSource<bool> Proof);
    private readonly ConcurrentDictionary<Guid, UnifiedLocalCancel> _unifiedLocalCancels = new();
    private readonly ConcurrentDictionary<Guid, UnifiedLocalCancel> _unifiedRemovalProofs = new();

    private bool IsUnifiedCancelLink(GatewayZoneSession source, ZoneAdmissionBinding admission) =>
        _distributedAdmission && _options.ExperimentalOwnershipTransfer && IsOwnedExchangeLink(source) &&
        source.Node != null && admission.MatchesNode(source.Node);

    private bool HandleUnifiedLocalCancelAck(GatewayZoneSession source, ReadOnlySpan<byte> packet)
    {
        bool durable = ZoneAdmissionPackets.TryReadDurableRemovalAck(packet, out var ack, out var generation, out var id);
        if (!durable && !ZoneAdmissionPackets.TryReadOwnedCancelAck(packet, out ack, out generation, out id)) return false;
        if (!(durable ? _unifiedRemovalProofs : _unifiedLocalCancels).TryGetValue(id, out var pending)) return false;
        var req = pending.Request;
        if (!ReferenceEquals(source, pending.Source) || !IsUnifiedCancelLink(source, pending.Admission) ||
            generation != pending.Admission.Generation || ack.CharId != req.CharId ||
            ack.ClientSessionId != req.ClientSessionId || ack.OwnershipEpoch != req.OwnershipEpoch ||
            ack.TransferId != req.TransferId) return false;
        pending.Proof.TrySetResult(true);
        return true;
    }

    // Coordinator building block only. Caller must own the durable transfer and retain all barriers.
    // True proves local cancellation, not MySQL release or Redis reservation retirement.
    private async Task<bool> RequestUnifiedLocalCancellationAsync(GatewayZoneSession source,
        ZoneAdmissionBinding admission, ZoneOwnedCancel request, CancellationToken ct, bool durable = false)
    {
        if (!IsUnifiedCancelLink(source, admission) || request.CharId == 0 || request.ClientSessionId == 0 ||
            request.OwnershipEpoch == 0 || request.TransferId == Guid.Empty) return false;
        var id = admission.ReservationId;
        var pending = new UnifiedLocalCancel(source, admission, request,
            new(TaskCreationOptions.RunContinuationsAsynchronously));
        var registry = durable ? _unifiedRemovalProofs : _unifiedLocalCancels;
        if (!registry.TryAdd(id, pending)) return false;
        try
        {
            byte[] packet = ZoneAdmissionPackets.BuildOwnedCancel(request, admission.Generation, id);
            for (int i = 0; i < 3; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsUnifiedCancelLink(source, admission) || !source.Send(packet)) return false;
                var completed = await Task.WhenAny(pending.Proof.Task, Task.Delay(1000, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (completed == pending.Proof.Task)
                    return await pending.Proof.Task.ConfigureAwait(false) && IsUnifiedCancelLink(source, admission);
            }
            return false;
        }
        finally
        {
            ((ICollection<KeyValuePair<Guid, UnifiedLocalCancel>>)registry).Remove(new(id, pending));
        }
    }
    private readonly ConcurrentDictionary<Guid, byte> _unifiedDurableCancels = new();

    // Caller serializes the failed entry and stops all save/entry producers.
    // No live caller until unified entry orchestration is implemented.
    // Caller must retain exclusive failed-entry ownership through retirement.
    private async Task<bool> CompleteUnifiedCancellationAsync(AdmissionOwnershipBinding binding,
        CancellationToken ct, UnifiedRecovery? recovery = null)
    {
        var admission = binding.Admission;
        var owned = binding.Owned;
        var source = owned.Session;
        var reserved = owned.Ownership;
        var store = _store;
        if (store == null) return false;
        bool Current() => ReferenceEquals(store, _store) && !store.IsFaulted &&
            _ownedBindings.IsCurrent(owned) && IsUnifiedCancelLink(source, admission) &&
            _admissionCharacters.TryGetValue(binding.Character, out var byChar) && ReferenceEquals(byChar, admission) &&
            _admissionBindings.TryGetValue(binding.ReservationId, out var byId) && ReferenceEquals(byId, admission) &&
            _unifiedEntries.TryGetValue(binding.Character, out var pending) && ReferenceEquals(pending.Binding, binding);
        if (recovery?.RemovalProof == true) return RetireUnifiedCancellation(binding, recovery);
        // Share the final-save admission lock: neither worker may start while the other owns this reservation.
        lock (_travelLock)
        {
            if (!admission.IsUnified || !Current() ||
                _unifiedFinalInFlight.Contains(binding.ReservationId) ||
                _unifiedFinalReleased.ContainsKey(binding.ReservationId) ||
                !_unifiedDurableCancels.TryAdd(binding.ReservationId, 0)) return false;
        }
        try
        {
            admission.RequestLeaveRetry();
            var request = new ZoneOwnedCancel { CharId = binding.Character, ClientSessionId = binding.SessionId,
                OwnershipEpoch = binding.OwnershipEpoch, TransferId = binding.TransferId };
            if (recovery?.LocalProof != true)
            {
                if (!await RequestUnifiedLocalCancellationAsync(source, admission, request, ct).ConfigureAwait(false) || !Current()) return false;
                if (recovery != null) recovery.LocalProof = true;
            }
            if (!Current()) return false;
            if (recovery?.DurableReleased != true &&
                (!await store.ReleaseCancelledOwnershipAsync(reserved, ct).ConfigureAwait(false) || !Current())) return false;
            if (await store.LoadOwnershipForAdmissionAsync(reserved.CharId, ct).ConfigureAwait(false) !=
                (reserved with { Phase = PlayerOwnershipPhase.Released }) || !Current()) return false;
            if (recovery != null) recovery.DurableReleased = true;
            if (await admission.ReleaseUnifiedCancelledAsync(ct, localProof: true).ConfigureAwait(false) != ZoneAdmissionResult.Granted)
                return false;
            if (!await RequestUnifiedLocalCancellationAsync(source, admission, request, ct, durable: true)
                .ConfigureAwait(false) || !Current()) return false;
            if (recovery == null) return false;
            if (!await PersistZoneCancellationAsync(admission, reserved, ct).ConfigureAwait(false) || !Current()) return false;
            recovery.RemovalProof = true;
            return RetireUnifiedCancellation(binding, recovery);
        }
        finally { _unifiedDurableCancels.TryRemove(binding.ReservationId, out _); }
    }
    // Only called after exact local cancellation proof and both durable releases.
    // No account claim or final-save barrier is removed here.
    private bool RetireUnifiedCancellation(AdmissionOwnershipBinding binding, UnifiedRecovery recovery)
    {
        var owned = binding.Owned;
        var admission = binding.Admission;
        var client = owned.AccountClient;
        var source = owned.Session;
        if (client == null) return false;
        lock (client.ZoneLock)
        lock (_travelLock)
        {
            var node = source.Node;
            bool detached = client.ZoneId == 0 && _savePending.ContainsKey(binding.Character) &&
                _finalSources.TryGetValue(binding.Character, out var finalSource) && ReferenceEquals(finalSource, source);
            if (!admission.IsUnified || !admission.LeaveRequested || !admission.IsClosed ||
                !recovery.RemovalProof || !ReferenceEquals(recovery.Binding, binding) ||
                !IsUnifiedCancelLink(source, admission) || node == null ||
                client.ClientSessionId != binding.SessionId || client.CharId != binding.Character ||
                client.IsEnterConfirmed ||
                (recovery.RouteRetired || detached ? client.ZoneId != 0 :
                    client.ZoneId != binding.ZoneId || client.ZoneSeq != node.Seq ||
                    !ReferenceEquals(client.GetZoneSession(), source)) ||
                (!detached && (_savePending.ContainsKey(binding.Character) || _finalSources.ContainsKey(binding.Character))) ||
                _unifiedFinalInFlight.Contains(binding.ReservationId) || _unifiedFinalReleased.ContainsKey(binding.ReservationId) ||
                (_unifiedEntries.TryGetValue(binding.Character, out var pending) && !ReferenceEquals(pending.Binding, binding)) ||
                (_admissionBindings.TryGetValue(binding.ReservationId, out var byId) && !ReferenceEquals(byId, admission)) ||
                !_admissionCharacters.TryGetValue(binding.Character, out var byChar) || !ReferenceEquals(byChar, admission))
                return false;
            if (detached) recovery.RouteRetired = true;
            if (!recovery.RouteRetired)
            {
                if (!client.ClearZoneIf(binding.ZoneId)) return false;
                ZoneRouter.ReleaseSlot(node);
                recovery.RouteRetired = true;
            }
            if (!_ownedBindings.RetireCancelledExact(owned)) return false;
            if (pending != null && !_unifiedEntries.TryRemove(new KeyValuePair<ulong, UnifiedPending>(binding.Character, pending))) return false;
            if (byId != null && !_admissionBindings.TryRemove(new KeyValuePair<Guid, ZoneAdmissionBinding>(binding.ReservationId, admission))) return false;
            if (_earlyUnifiedRestores.TryGetValue(binding.ReservationId, out var early))
            {
                if (!ReferenceEquals(early.Admission, admission) || !ReferenceEquals(early.Client, client) ||
                    !ReferenceEquals(early.Source, source) || early.Reserved != owned.Ownership ||
                    !_earlyUnifiedRestores.TryRemove(new KeyValuePair<Guid, EarlyUnifiedRestore>(binding.ReservationId, early))) return false;
            }
            // Character barrier is removed last; any partial failure retains it.
            ConfirmOwnedClaimFinal(owned);
            if (!_admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(binding.Character, admission))) return false;
            if (detached)
            {
                _states.TryRemove(binding.Character, out _);
                _finalSources.Remove(binding.Character);
                _savePending.Remove(binding.Character);
            }
            return true;
        }
    }
}
