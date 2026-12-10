using System;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Protected by _travelLock; bound concurrent receipt verification.
    private readonly HashSet<Guid> _unifiedFinalInFlight = new();
    private const int UnifiedFinalVerificationLimit = 8;
    // Retain proof while the exact admission remains fenced; no eviction before retirement.
    private readonly Dictionary<Guid, AdmissionOwnershipBinding> _unifiedFinalReleased = new();

    // Protected by _travelLock. Pending proofs are never evicted before retirement.
    private readonly Dictionary<Guid, ZoneOwnedSaveAck> _unifiedFinalAckPending = new();
    private readonly HashSet<Guid> _unifiedFinalCleanupConfirmed = new();
    private readonly HashSet<Guid> _zoneProofInFlight = new();
    private readonly HashSet<Guid> _zoneProofPersisted = new();
    private long _nextFinalAckRetry;
    private int _finalRetryOffset;

    // Snapshot under travel lock, then acquire locks in the established order.
    private void RetryUnifiedFinalRetirement()
    {
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer) return;
        List<AdmissionOwnershipBinding> ready = new();
        lock (_travelLock)
            foreach (var id in _unifiedFinalCleanupConfirmed)
                if (_unifiedFinalReleased.TryGetValue(id, out var binding)) ready.Add(binding);
        foreach (var binding in ready)
            TryRetireUnifiedFinal(binding);
    }

    private void TryRetireUnifiedFinal(AdmissionOwnershipBinding binding)
    {
        var client = binding.Owned.AccountClient;
        if (client == null) return;
        var id = binding.ReservationId;
        var character = binding.Character;
        var admission = binding.Admission;
        var source = binding.Owned.Session;
        lock (client.ZoneLock)
        lock (_travelLock)
        {
            if (client.ZoneId != 0 || client.ClientSessionId != binding.SessionId ||
                client.CharId != character || !admission.IsUnified || !admission.LeaveRequested ||
                !_unifiedFinalCleanupConfirmed.Contains(id) ||
                !_unifiedFinalReleased.TryGetValue(id, out var proof) || !ReferenceEquals(proof, binding) ||
                !_unifiedFinalAckPending.TryGetValue(id, out var ack) ||
                !binding.Owned.MatchesCommittedFinalAck(source, ack) ||
                !_savePending.ContainsKey(character) || !_finalSources.TryGetValue(character, out var owner) ||
                !ReferenceEquals(owner, source) ||
                !_admissionCharacters.TryGetValue(character, out var byChar) || !ReferenceEquals(byChar, admission) ||
                (_unifiedEntries.TryGetValue(character, out var pending) && !ReferenceEquals(pending.Binding, binding)) ||
                (_admissionBindings.TryGetValue(id, out var byId) && !ReferenceEquals(byId, admission)) ||
                _earlyUnifiedRestores.ContainsKey(id) || _unifiedFinalInFlight.Contains(id)) return;
            if (_zoneRecoveryRegistry != null || _zoneRecoveryProducer != null)
            {
                if (!_zoneProofPersisted.Contains(id))
                {
                    if (_zoneProofInFlight.Count < 8 && _zoneProofInFlight.Add(id))
                        _ = Task.Run(() => PersistZoneFinalRemovalAsync(binding, ack.SaveRevision));
                    return;
                }
            }
            // Detach/Kick already retired the local slot. Never decrement it here.
            if (!_ownedBindings.RetireCancelledExact(binding.Owned)) return;
            if (pending != null && !_unifiedEntries.TryRemove(new KeyValuePair<ulong, UnifiedPending>(character, pending))) return;
            if (byId != null && !_admissionBindings.TryRemove(new KeyValuePair<Guid, ZoneAdmissionBinding>(id, admission))) return;
            // Account finalization is exact-binding scoped. Keep travel fenced until it is called.
            ConfirmOwnedClaimFinal(binding.Owned);
            if (!_admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(character, admission))) return;
            _states.TryRemove(character, out _);
            _finalSources.Remove(character);
            _savePending.Remove(character);
            _zoneProofPersisted.Remove(id);
            _unifiedFinalCleanupConfirmed.Remove(id);
            _unifiedFinalAckPending.Remove(id);
            _unifiedFinalReleased.Remove(id);
            // CheckAdmissionTravel resumes parked entries outside these locks.
        }
    }

    private bool HandleUnifiedFinalCleanupAck(GatewayZoneSession source, ReadOnlySpan<byte> packet)
    {
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer || !IsOwnedExchangeLink(source) ||
            !ZoneAdmissionPackets.TryReadFinalCleanupAck(packet, out var ack, out var generation, out var id)) return false;
        lock (_travelLock)
        {
            if (!_unifiedFinalReleased.TryGetValue(id, out var binding) || generation != binding.Generation ||
                !_unifiedFinalAckPending.TryGetValue(id, out var expected) || !expected.Equals(ack) ||
                !binding.Admission.MatchesOwnershipSource(source) || !binding.Owned.MatchesCommittedFinalAck(source, ack) ||
                !_ownedBindings.IsCurrent(binding.Owned) || !_savePending.ContainsKey(binding.Character) ||
                !_finalSources.TryGetValue(binding.Character, out var owner) || !ReferenceEquals(owner, source)) return false;
            _unifiedFinalCleanupConfirmed.Add(id);
            return true;
        }
    }

    private void RetryUnifiedFinalAcks(long now)
    {
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer) return;
        lock (_travelLock)
        {
            if (now < _nextFinalAckRetry) return;
            _nextFinalAckRetry = now + 5000;
            int budget = 32;
            var items = new List<KeyValuePair<Guid, ZoneOwnedSaveAck>>(_unifiedFinalAckPending);
            if (items.Count == 0) return;
            int start = _finalRetryOffset % items.Count;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[(start + i) % items.Count];
                _finalRetryOffset = (start + i + 1) % items.Count;
                if (budget == 0) { _finalRetryOffset = (start + i) % items.Count; break; }
                if (_unifiedFinalCleanupConfirmed.Contains(item.Key) || !_unifiedFinalReleased.TryGetValue(item.Key, out var binding)) continue;
                var source = binding.Owned.Session;
                if (!IsOwnedExchangeLink(source) || !binding.Admission.MatchesOwnershipSource(source) ||
                    !_ownedBindings.IsCurrent(binding.Owned) || !binding.Owned.MatchesCommittedFinalAck(source, item.Value)) continue;
                budget--;
                source.Send(ZoneAdmissionPackets.BuildOwnedSaveAck(item.Value, binding.Generation, item.Key));
            }
        }
    }

    // ACK authorizes Zone snapshot cleanup only; travel and account fences remain.
    private bool HandleUnifiedFinalSave(GatewayZoneSession source, ZoneOwnedSave save,
        Guid generation, Guid reservation)
    {
        if (!save.Release || save.State == null || !IsOwnedExchangeLink(source)) return false;
        var store = _store;
        if (store == null || !store.SupportsDurableOwnership || !store.SupportsFinalSaveReceipts) return false;
        var character = save.State.CharId;
        lock (_travelLock)
        {
            if (!_unifiedEntries.TryGetValue(character, out var pending)) return false;
            var binding = pending.Binding;
            if (generation != binding.Generation || reservation != binding.ReservationId ||
                !IsUnifiedFinalCurrent(source, save, binding)) return false;
            if (_unifiedFinalReleased.TryGetValue(reservation, out var released))
                {
                if (!ReferenceEquals(released, binding) || !binding.MatchesCommittedFinal(source, save)) return false;
                SendUnifiedFinalAck(source, save, binding);
                return true;
            }
            // SubmitSave freezes and compares the payload. Do not accept a second
            // request as a new verification while the first is still running.
            if (_unifiedFinalInFlight.Contains(reservation) || _unifiedDurableCancels.ContainsKey(reservation)) return false;
            if (_unifiedFinalInFlight.Count >= UnifiedFinalVerificationLimit) return false;
            _unifiedFinalInFlight.Add(reservation);
            Interlocked.Increment(ref _ownedSaveCompletions);
            try
            {
                var task = binding.Owned.SubmitSave(store, save);
                _ = VerifyUnifiedFinalAsync(source, save, binding, store, task);
            }
            catch
            {
                _unifiedFinalInFlight.Remove(reservation);
                Interlocked.Decrement(ref _ownedSaveCompletions);
                throw;
            }
            return true;
        }
    }

    // Caller holds _travelLock. A send is not evidence that Zone processed the ACK.
    private void SendUnifiedFinalAck(GatewayZoneSession source, ZoneOwnedSave save,
        AdmissionOwnershipBinding binding)
    {
        if (!IsUnifiedFinalCurrent(source, save, binding) ||
            !_unifiedFinalReleased.TryGetValue(binding.ReservationId, out var proof) ||
            !ReferenceEquals(proof, binding) || !binding.MatchesCommittedFinal(source, save)) return;
        var ack = new ZoneOwnedSaveAck
        {
            CharId = binding.Character, OwnershipEpoch = binding.OwnershipEpoch,
            SaveRevision = save.State.SaveRevision, TransferId = binding.TransferId, Release = true
        };
        _unifiedFinalAckPending[binding.ReservationId] = ack;
        source.Send(ZoneAdmissionPackets.BuildOwnedSaveAck(ack, binding.Generation, binding.ReservationId));
    }

    // Caller holds _travelLock. Never infer authorization from the DB receipt alone.
    private bool IsUnifiedFinalCurrent(GatewayZoneSession source, ZoneOwnedSave save,
        AdmissionOwnershipBinding binding) =>
        _distributedAdmission && _options.ExperimentalOwnershipTransfer &&
        IsOwnedExchangeLink(source) && binding.Admission.IsUnified &&
        binding.Admission.LeaveRequested && binding.Admission.MatchesOwnershipSource(source) &&
        binding.Owned.Matches(source, save) && _ownedBindings.IsCurrent(binding.Owned) &&
        _savePending.ContainsKey(binding.Character) &&
        _finalSources.TryGetValue(binding.Character, out var finalSource) && ReferenceEquals(finalSource, source) &&
        _unifiedEntries.TryGetValue(binding.Character, out var pending) && ReferenceEquals(pending.Binding, binding) &&
        _admissionCharacters.TryGetValue(binding.Character, out var byChar) && ReferenceEquals(byChar, binding.Admission) &&
        _admissionBindings.TryGetValue(binding.ReservationId, out var byId) && ReferenceEquals(byId, binding.Admission);

    private async Task VerifyUnifiedFinalAsync(GatewayZoneSession source, ZoneOwnedSave save,
        AdmissionOwnershipBinding binding, WriteBehindPlayerStore store, Task<bool> task)
    {
        try
        {
            if (!await task.ConfigureAwait(false)) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await store.HasCommittedFinalAsync(save.State, save.TransferId, timeout.Token).ConfigureAwait(false)) return;
            var expected = new PlayerOwnershipSnapshot(binding.Character, binding.OwnershipEpoch,
                save.State.SaveRevision, binding.TransferId, PlayerOwnershipPhase.Released);
            if (await store.LoadOwnershipForAdmissionAsync(binding.Character, timeout.Token).ConfigureAwait(false) != expected) return;
            lock (_travelLock)
            {
                if (!ReferenceEquals(store, _store) || !IsUnifiedFinalCurrent(source, save, binding) ||
                    !binding.MatchesCommittedFinal(source, save)) return;
            }
            // The authenticated final wire is the Zone's local removal proof.
            // Never use the unclaimed release path for an activated character.
            if (await binding.Admission.ReleaseUnifiedFinalAsync(source, binding.SessionId,
                    binding.Character, timeout.Token).ConfigureAwait(false) != Core.Redis.ZoneAdmissionResult.Granted) return;
            lock (_travelLock)
            {
                if (!ReferenceEquals(store, _store) || !IsUnifiedFinalCurrent(source, save, binding) ||
                    !binding.MatchesCommittedFinal(source, save)) return;
                _unifiedFinalReleased[binding.ReservationId] = binding;
                SendUnifiedFinalAck(source, save, binding);
                LogThrottle.Warning("gw.unified-final-released", 5000,
                    "[Admission] final receipt and Redis release verified; retirement pending. charId={0}", binding.Character);
            }
        }
        catch (Exception)
        {
            LogThrottle.Warning("gw.unified-final-failed", 5000,
                "[Admission] final receipt not verified. charId={0}", binding.Character);
        }
        finally
        {
            lock (_travelLock) _unifiedFinalInFlight.Remove(binding.ReservationId);
            Interlocked.Decrement(ref _ownedSaveCompletions);
        }
    }
}
