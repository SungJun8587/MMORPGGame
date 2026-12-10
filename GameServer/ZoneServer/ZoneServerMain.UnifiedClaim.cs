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
    // Zone control queue only. Explicit staging flag; never creates a player.
    private void TryStartUnifiedClaim(IDurablePlayerOwnershipStore store, ZoneAdmissionAuthority authority,
        BattleZone zone, ZoneLinkSession source, byte[] packet, Guid id, AdmissionEntry entry)
    {
        if (!_unifiedClaimStaging || entry.Cancelled || entry.Claimed || entry.ClaimUncertain ||
            entry.RestoreValidationInFlight || !entry.RestoreAuthorized || entry.UnifiedAttempt == null ||
            entry.UnifiedAttempt.IsCancelled || Volatile.Read(ref _unifiedPreflightInFlight) >= 8 ||
            !ZoneAdmissionPackets.TryReadOwnedEnter(packet, out var req, out var generation, out var reservation) ||
            generation != _zoneGeneration || reservation != id || entry.Session != req.ClientSessionId ||
            !MatchesUnifiedRestore(entry, source, req.CharId, req.OwnershipEpoch, req.TransferId) ||
            _clientRoutes.ContainsKey(req.ClientSessionId)) return;
        var authorization = new ZoneOwnedActivate { CharId = req.CharId, ClientSessionId = req.ClientSessionId,
            OwnershipEpoch = req.OwnershipEpoch, TransferId = req.TransferId };
        if (!zone.CanAcceptOwnedEntry(authorization, source, req.HeroId)) return;
        // Fence cancellation before dispatch; uncertainty survives a failed control post.
        entry.ClaimUncertain = true;
        Interlocked.Increment(ref _unifiedPreflightInFlight);
        _ = RunUnifiedClaimAsync(store, authority, zone, source, req, generation, id, entry, entry.UnifiedAttempt);
    }

    private async Task RunUnifiedClaimAsync(IDurablePlayerOwnershipStore store, ZoneAdmissionAuthority authority,
        BattleZone zone, ZoneLinkSession source, ZoneOwnedEnter req, Guid generation, Guid id,
        AdmissionEntry entry, UnifiedClaimAttempt attempt)
    {
        bool observed = false, ownershipValid = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            var expected = new PlayerOwnershipSnapshot(req.CharId, req.OwnershipEpoch, 0, req.TransferId, PlayerOwnershipPhase.Active);
            if (await store.LoadOwnershipAsync(req.CharId, ct).ConfigureAwait(false) == expected && !attempt.IsCancelled)
            {
                await attempt.ClaimOnceAsync(ct).ConfigureAwait(false);
                observed = await attempt.ObserveClaimAsync(ct).ConfigureAwait(false) == ZoneAdmissionResult.Granted;
                ownershipValid = observed && await store.LoadOwnershipAsync(req.CharId, ct).ConfigureAwait(false) == expected;
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (Exception ex)
        {
            ownershipValid = false;
            LogThrottle.Warning("zone.unified-claim-error", 5000, "[Admission] claim staging failed: {0}", ex.GetType().Name);
        }
        try
        {
            zone.PostControl(z =>
            {
                if (!ReferenceEquals(_zone, zone) || generation != _zoneGeneration ||
                    !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority) ||
                    !_admissionEntries.TryGetValue(id, out var current) || !ReferenceEquals(current, entry) ||
                    !ReferenceEquals(entry.UnifiedAttempt, attempt)) return;
                entry.Claimed = observed;
                entry.ClaimUncertain = !observed && attempt.MayHaveDispatched;
                entry.PreflightResult = observed && ownershipValid && !entry.Cancelled && !attempt.IsCancelled && AdmissionLink(source)
                    ? ZoneAdmissionResult.Granted : ZoneAdmissionResult.Unavailable;
                if (_unifiedActivationStaging && entry.PreflightResult == ZoneAdmissionResult.Granted)
                    TryActivateUnifiedEntry(zone, source, req, generation, id, entry);
                // A confirmed claim is retained even if cancelled or ownership changed.
                // Activation is opt-in; ambiguous claims remain fenced.
                LogThrottle.Warning("zone.unified-claim-staging", 5000,
                    "[Admission] claim observed={0}, ownership valid={1}; activation staging evaluated.", observed, ownershipValid);
            });
        }
        finally { Interlocked.Decrement(ref _unifiedPreflightInFlight); }
    }
}
