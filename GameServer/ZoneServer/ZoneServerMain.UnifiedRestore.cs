using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

public sealed partial class ZoneServerMain
{
    // Zone-thread only. Retain character binding until exact local cancellation.
    private readonly Dictionary<ulong, Guid> _unifiedRestoreCharacters = new();

    private static bool MatchesUnifiedRestore(AdmissionEntry entry, ZoneLinkSession source,
        ulong character, ulong epoch, Guid transfer) => entry.Unified &&
        ReferenceEquals(entry.Source, source) && entry.Character == character &&
        entry.OwnershipEpoch == epoch && entry.TransferId == transfer;

    private bool HandleUnifiedOwnedRestore(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var zone = _zone;
        var store = Volatile.Read(ref _unifiedStore);
        var authority = _admissionAuthority;
        if (zone == null || store == null || authority == null || !AdmissionLink(source) ||
            !ZoneAdmissionPackets.TryReadOwnedRestore(packet, out var req, out var generation, out var id) ||
            generation != _zoneGeneration) return false;
        return zone.PostControl(z =>
        {
            if (!ReferenceEquals(_zone, zone) || !AdmissionLink(source) || generation != _zoneGeneration ||
                !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority) ||
                Volatile.Read(ref _unifiedPreflightInFlight) >= 8) return;
            ulong character = req.State.CharId;
            if (_admissionEntries.TryGetValue(id, out var entry))
            {
                if (!MatchesUnifiedRestore(entry, source, character, req.State.OwnershipEpoch, req.TransferId) ||
                    entry.Cancelled || entry.RestoreValidationInFlight) return;
            }
            else
            {
                if (_admissionEntries.Count >= 100000 || _unifiedRestoreCharacters.ContainsKey(character)) return;
                entry = new AdmissionEntry { Unified = true, Source = source, Character = character,
                    OwnershipEpoch = req.State.OwnershipEpoch, TransferId = req.TransferId };
                _admissionEntries.Add(id, entry);
                _unifiedRestoreCharacters.Add(character, id);
            }
            entry.RestoreValidationInFlight = true;
            Interlocked.Increment(ref _unifiedPreflightInFlight);
            _ = ValidateUnifiedRestoreAsync(store, authority, zone, source, req, generation, id, entry);
        });
    }

    private async Task ValidateUnifiedRestoreAsync(IDurablePlayerOwnershipStore store, ZoneAdmissionAuthority authority,
        BattleZone zone, ZoneLinkSession source, ZoneOwnedRestore req, Guid generation, Guid id, AdmissionEntry entry)
    {
        bool granted = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            var expected = new PlayerOwnershipSnapshot(req.State.CharId, req.State.OwnershipEpoch, 0,
                req.TransferId, PlayerOwnershipPhase.Restoring);
            var before = await store.LoadOwnershipAsync(expected.CharId, ct).ConfigureAwait(false);
            if (before == expected && await authority.VerifyRestoreReservationAsync(generation, id, ct).ConfigureAwait(false) == ZoneAdmissionResult.Granted)
                granted = await store.LoadOwnershipAsync(expected.CharId, ct).ConfigureAwait(false) == expected;
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            granted = false;
            LogThrottle.Warning("zone.unified-restore-validation", 5000, "[Admission] restore validation failed: {0}", ex.GetType().Name);
        }
        try
        {
            zone.PostControl(z =>
            {
                if (!_admissionEntries.TryGetValue(id, out var current) || !ReferenceEquals(current, entry)) return;
                entry.RestoreValidationInFlight = false;
                if (!granted || entry.Cancelled || !ReferenceEquals(_zone, zone) || !AdmissionLink(source) ||
                    generation != _zoneGeneration || !ReferenceEquals(_unifiedStore, store) ||
                    !ReferenceEquals(_admissionAuthority, authority) ||
                    !MatchesUnifiedRestore(entry, source, req.State.CharId, req.State.OwnershipEpoch, req.TransferId)) return;
                if (!zone.TryStageOwnedRestore(req, out var ack, source)) return;
                entry.RestoreStaged = true;
                source.Send(ZoneAdmissionPackets.BuildOwnedRestoreAck(ack, generation, id));
            });
        }
        finally { Interlocked.Decrement(ref _unifiedPreflightInFlight); }
    }

    private bool HandleUnifiedOwnedActivate(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var zone = _zone;
        if (zone == null || !AdmissionLink(source) ||
            !ZoneAdmissionPackets.TryReadOwnedActivate(packet, out var req, out var generation, out var id) ||
            generation != _zoneGeneration) return false;
        return zone.PostControl(z =>
        {
            if (!ReferenceEquals(_zone, zone) || !AdmissionLink(source) || generation != _zoneGeneration ||
                !_admissionEntries.TryGetValue(id, out var entry) ||
                !MatchesUnifiedRestore(entry, source, req.CharId, req.OwnershipEpoch, req.TransferId) ||
                entry.Cancelled || entry.RestoreValidationInFlight || !entry.RestoreStaged || (entry.Session != 0 && entry.Session != req.ClientSessionId)) return;
            if (!zone.TryAuthorizeOwnedRestore(req, out var ack, source)) return;
            entry.Session = req.ClientSessionId;
            entry.RestoreAuthorized = true;
            source.Send(ZoneAdmissionPackets.BuildOwnedActivateAck(ack, generation, id));
        });
    }

    private bool HandleUnifiedOwnedCancel(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var zone = _zone;
        if (zone == null || !AdmissionLink(source) ||
            !ZoneAdmissionPackets.TryReadOwnedCancel(packet, out var req, out var generation, out var id) ||
            generation != _zoneGeneration) return false;
        return zone.PostControl(z =>
        {
            if (!ReferenceEquals(_zone, zone) || !AdmissionLink(source) || generation != _zoneGeneration) return;
            if (!_admissionEntries.TryGetValue(id, out var entry))
            {
                if (_admissionEntries.Count < 100000)
                    _admissionEntries.Add(id, new AdmissionEntry { Unified = true, Cancelled = true, Source = source,
                        Character = req.CharId, Session = req.ClientSessionId, OwnershipEpoch = req.OwnershipEpoch, TransferId = req.TransferId });
                return;
            }
            if (!MatchesUnifiedRestore(entry, source, req.CharId, req.OwnershipEpoch, req.TransferId) ||
                (entry.Session != 0 && entry.Session != req.ClientSessionId)) return;
            entry.Session = req.ClientSessionId;
            if (entry.DurableRemovalVerified)
            {
                SendDurableRemovalProof(entry, generation, id);
                return;
            }
            CancelUnifiedLocal(zone, id, entry);
            // Replay local proof after a confirmed claimed release, without touching a newer entry.
            if (entry.ClaimedReservationReleased && entry.RestoreCancelled &&
                !entry.ActivationAttempted && !entry.Activated)
            {
                var proof = new ZoneOwnedCancelAck { CharId = entry.Character,
                    ClientSessionId = entry.Session, OwnershipEpoch = entry.OwnershipEpoch,
                    TransferId = entry.TransferId };
                source.Send(ZoneAdmissionPackets.BuildOwnedCancelAck(proof, generation, id));
                return;
            }
            // This ACK proves local cancellation only, never durable release.
            if (entry.RestoreCancelled && !entry.RestoreValidationInFlight &&
                !entry.Claimed && !entry.ClaimUncertain && !entry.Activated && !entry.ActivationAttempted &&
                entry.UnifiedAttempt?.MayHaveDispatched != true &&
                zone.IsAdmissionRemovalVerified(entry.Session, entry.Character))
            {
                var ack = new ZoneOwnedCancelAck { CharId = entry.Character,
                    ClientSessionId = entry.Session, OwnershipEpoch = entry.OwnershipEpoch,
                    TransferId = entry.TransferId };
                source.Send(ZoneAdmissionPackets.BuildOwnedCancelAck(ack, generation, id));
            }
            TryRecoverUnifiedCancellation(zone, generation, id, entry);
            TryRecoverNeverActivatedClaim(zone, generation, id, entry);
        });
    }

    private void SendDurableRemovalProof(AdmissionEntry entry, Guid generation, Guid id)
    {
        if (!entry.DurableRemovalVerified || !entry.Cancelled || !entry.RestoreCancelled ||
            entry.ActivationAttempted || entry.Activated || generation != _zoneGeneration || !AdmissionLink(entry.Source)) return;
        var ack = new ZoneOwnedCancelAck { CharId = entry.Character, ClientSessionId = entry.Session,
            OwnershipEpoch = entry.OwnershipEpoch, TransferId = entry.TransferId };
        // Also replay local proof for a Gateway retry that has not cached it yet.
        entry.Source.Send(ZoneAdmissionPackets.BuildOwnedCancelAck(ack, generation, id));
        entry.Source.Send(ZoneAdmissionPackets.BuildDurableRemovalAck(ack, generation, id));
    }

    // Zone control thread only. This is local cleanup, not durable release proof.
    private void CancelUnifiedLocal(BattleZone zone, Guid id, AdmissionEntry entry)
    {
        entry.Cancelled = true;
        entry.PreflightResult = null;
        entry.UnifiedAttempt?.Cancel();
        if (entry.Claimed || entry.ClaimUncertain || entry.Activated || entry.ActivationAttempted ||
            entry.UnifiedAttempt?.MayHaveDispatched == true) return;
        if (entry.RestoreStaged && !entry.RestoreCancelled)
        {
            if (entry.Session == 0) return;
            var request = new ZoneOwnedCancel { CharId = entry.Character,
                ClientSessionId = entry.Session, OwnershipEpoch = entry.OwnershipEpoch,
                TransferId = entry.TransferId };
            if (!zone.TryCancelOwnedRestore(request, entry.Source)) return;
        }
        // A pending validation cannot stage after Cancelled is set on this queue.
        entry.RestoreCancelled = true;
        if (_unifiedRestoreCharacters.TryGetValue(entry.Character, out var bound) && bound == id)
            _unifiedRestoreCharacters.Remove(entry.Character);
        // Keep the reservation tombstone; never acknowledge durable release here.
    }

}
