using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

public sealed partial class ZoneServerMain
{
    // Control queue only. Never use absence of an entity as proof of durable release.
    private void TryRecoverNeverActivatedClaim(BattleZone zone, Guid generation, Guid id, AdmissionEntry entry)
    {
        var store = Volatile.Read(ref _unifiedStore);
        var authority = _admissionAuthority;
        if (store == null || authority == null || generation != _zoneGeneration ||
            !entry.Unified || !entry.Cancelled || !entry.Claimed || entry.ClaimUncertain ||
            entry.Activated || entry.ActivationAttempted || entry.RestoreValidationInFlight ||
            entry.RecoveryInFlight || entry.ClaimedReservationReleased || entry.Session == 0 ||
            entry.UnifiedAttempt?.IsCancelled != true || !AdmissionLink(entry.Source) ||
            _clientRoutes.ContainsKey(entry.Session) ||
            !_unifiedRestoreCharacters.TryGetValue(entry.Character, out var bound) || bound != id ||
            !zone.IsAdmissionRemovalVerified(entry.Session, entry.Character) ||
            Volatile.Read(ref _unifiedPreflightInFlight) >= 8) return;
        if (!entry.RestoreCancelled)
        {
            var cancel = new ZoneOwnedCancel { CharId = entry.Character, ClientSessionId = entry.Session,
                OwnershipEpoch = entry.OwnershipEpoch, TransferId = entry.TransferId };
            if (!zone.TryCancelOwnedRestore(cancel, entry.Source)) return;
            entry.RestoreCancelled = true;
        }
        // Exact local proof only: Gateway may now release revision-zero ownership.
        var ack = new ZoneOwnedCancelAck { CharId = entry.Character, ClientSessionId = entry.Session,
            OwnershipEpoch = entry.OwnershipEpoch, TransferId = entry.TransferId };
        entry.Source.Send(ZoneAdmissionPackets.BuildOwnedCancelAck(ack, generation, id));
        // Keep character index until release is confirmed.
        var expected = new PlayerOwnershipSnapshot(entry.Character, entry.OwnershipEpoch, 0,
            entry.TransferId, PlayerOwnershipPhase.Released);
        ulong session = entry.Session;
        entry.RecoveryInFlight = true;
        Interlocked.Increment(ref _unifiedPreflightInFlight);
        _ = RecoverNeverActivatedClaimAsync(store, authority, zone, generation, id, entry, expected, session);
    }

    private async Task RecoverNeverActivatedClaimAsync(IDurablePlayerOwnershipStore store,
        ZoneAdmissionAuthority authority, BattleZone zone, Guid generation, Guid id,
        AdmissionEntry entry, PlayerOwnershipSnapshot expected, ulong session)
    {
        bool released = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            if (await store.LoadOwnershipAsync(expected.CharId, ct).ConfigureAwait(false) == expected)
                released = await authority.ReleaseClaimedOwnedAsync(generation, id, session, expected.CharId, ct)
                    .ConfigureAwait(false) == ZoneAdmissionResult.Granted;
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            released = false;
            LogThrottle.Warning("zone.unified-claimed-recovery", 5000,
                "[Admission] claimed recovery failed: {0}", ex.GetType().Name);
        }
        try
        {
            zone.PostControl(z =>
            {
                if (!_admissionEntries.TryGetValue(id, out var current) || !ReferenceEquals(current, entry)) return;
                entry.RecoveryInFlight = false;
                if (!released || !ReferenceEquals(_zone, zone) || generation != _zoneGeneration ||
                    !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority) ||
                    !entry.Cancelled || !entry.RestoreCancelled || entry.ActivationAttempted || entry.Activated ||
                    entry.Session != session || _clientRoutes.ContainsKey(session) ||
                    !zone.IsAdmissionRemovalVerified(session, expected.CharId) ||
                    !_unifiedRestoreCharacters.TryGetValue(expected.CharId, out var bound) || bound != id) return;
                entry.ClaimedReservationReleased = true;
                _unifiedRestoreCharacters.Remove(expected.CharId);
                entry.DurableRemovalVerified = true;
                SendDurableRemovalProof(entry, generation, id);
            });
        }
        finally { Interlocked.Decrement(ref _unifiedPreflightInFlight); }
    }
}
