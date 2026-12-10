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
    // Only known, locally cancelled, never-dispatched entries are eligible.
    // Gateway must independently establish durable release; this path never writes MySQL.
    private void TryRecoverUnifiedCancellation(BattleZone zone, Guid generation, Guid id, AdmissionEntry entry)
    {
        var store = Volatile.Read(ref _unifiedStore);
        var authority = _admissionAuthority;
        if (store == null || authority == null || !entry.Unified || !entry.Cancelled ||
            !entry.RestoreCancelled || entry.RestoreValidationInFlight || entry.RecoveryInFlight ||
            entry.Claimed || entry.ClaimUncertain || entry.Activated || entry.ActivationAttempted || entry.DurableRemovalVerified ||
            entry.UnifiedAttempt?.MayHaveDispatched == true || entry.Session == 0 ||
            !zone.IsAdmissionRemovalVerified(entry.Session, entry.Character) ||
            Volatile.Read(ref _unifiedPreflightInFlight) >= 8) return;
        var expected = new PlayerOwnershipSnapshot(entry.Character, entry.OwnershipEpoch, 0,
            entry.TransferId, PlayerOwnershipPhase.Released);
        entry.RecoveryInFlight = true;
        Interlocked.Increment(ref _unifiedPreflightInFlight);
        _ = RecoverUnifiedCancellationAsync(store, authority, zone, generation, id, entry, expected);
    }

    private async Task RecoverUnifiedCancellationAsync(IDurablePlayerOwnershipStore store,
        ZoneAdmissionAuthority authority, BattleZone zone, Guid generation, Guid id,
        AdmissionEntry entry, PlayerOwnershipSnapshot expected)
    {
        bool released = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            if (await store.LoadOwnershipAsync(expected.CharId, ct).ConfigureAwait(false) == expected)
                released = await authority.ReleaseUnclaimedOwnedAsync(generation, id, ct).ConfigureAwait(false)
                    == ZoneAdmissionResult.Granted;
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            released = false;
            LogThrottle.Warning("zone.unified-cancel-recovery", 5000,
                "[Admission] cancellation recovery failed: {0}", ex.GetType().Name);
        }
        try
        {
            zone.PostControl(z =>
            {
                if (!_admissionEntries.TryGetValue(id, out var current) || !ReferenceEquals(current, entry)) return;
                entry.RecoveryInFlight = false;
                if (!released || !ReferenceEquals(_zone, zone) || generation != _zoneGeneration ||
                    !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority) ||
                    !AdmissionLink(entry.Source) || !entry.Cancelled || !entry.RestoreCancelled ||
                    !zone.IsAdmissionRemovalVerified(entry.Session, entry.Character)) return;
                if (entry.ActivationAttempted || entry.Activated || entry.Claimed || entry.ClaimUncertain ||
                    (_unifiedRestoreCharacters.TryGetValue(entry.Character, out var bound) && bound == id)) return;
                entry.DurableRemovalVerified = true;
                SendDurableRemovalProof(entry, generation, id);
                LogThrottle.Warning("zone.unified-cancel-released", 5000,
                    "[Admission] durable release observed and unclaimed reservation retired: {0}", id);
            });
        }
        finally { Interlocked.Decrement(ref _unifiedPreflightInFlight); }
    }
}
