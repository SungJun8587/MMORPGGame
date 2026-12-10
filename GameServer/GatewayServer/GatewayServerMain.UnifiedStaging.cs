using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Game.Generated;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private const int UnifiedAdmissionHighWater = 4096;

    // Caller owns _enterAttempts. Live startup guard remains mandatory.
    private async Task<bool> CompleteUnifiedEnterAsync(ParkedEnter request, ulong character, CancellationToken ct, Guid entryAttemptId, Action onDispatchArmed)
    {
        var client = request.Client;
        var store = _store;
        var node = _router.Find(request.ZoneId);
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer || store == null ||
            !store.SupportsDurableOwnership || store.IsFaulted || node == null || !IsOwnedExchangeLink(node.Session)) return false;
        // Soft backpressure only: never evict unresolved ownership obligations.
        if (_admissionBindings.Count >= UnifiedAdmissionHighWater)
        {
            LogThrottle.Warning("gw.unified-high-water", 5000, "[Gateway] unified admission backpressure: {0}", _admissionBindings.Count);
            return false;
        }
        var released = await store.LoadOwnershipAsync(character, ct).ConfigureAwait(false);
        if (released == null || released.Phase != PlayerOwnershipPhase.Released) return false;
        lock (client.ZoneLock)
        {
            if (!IsCurrentEnterClient(client, character) || client.ZoneId != 0 || !_retainExposedClaims ||
                !MarkAccountExposure(client)) return false;
        }
        if (!await SetEntryDispatchAsync(entryAttemptId, character, true).ConfigureAwait(false)) return false;
        onDispatchArmed();
        var admission = await ReserveAdmissionAsync(client, request.ZoneId, character).ConfigureAwait(false);
        if (admission == null) return false;
        PlayerOwnershipSnapshot? reserved = null;
        bool mutationAttempted = false;
        Guid transferId = Guid.NewGuid();
        try
        {
            if (!IsCurrentEnterClient(client, character) || client.ZoneId != 0 ||
                !ReferenceEquals(store, _store) || store.IsFaulted || !admission.MatchesNode(node)) return false;
            ct.ThrowIfCancellationRequested();
            // Record the intended epoch before the SQL mutation; evidence is not release authority.
            if (!await RecordZoneRecoveryIntentAsync(client, admission, released, transferId, ct, entryAttemptId).ConfigureAwait(false)) return false;
            mutationAttempted = true;
            reserved = await store.ReserveDurableOwnershipAsync(released, transferId, 2000, ct).ConfigureAwait(false);
            if (reserved == null) return false;
            var active = await RestoreAndAuthorizeOwnedAsync(node.Session, reserved, client, () => { }, ct, admission).ConfigureAwait(false);
            if (active == null) return false;
            lock (client.ZoneLock)
            {
                if (!IsCurrentEnterClient(client, character) || client.ZoneId != 0 ||
                    !ReferenceEquals(store, _store) || store.IsFaulted || !admission.MatchesNode(node) ||
                    admission.LeaveRequested || !IsOwnedExchangeLink(node.Session)) return false;
                lock (_travelLock)
                    if (_savePending.ContainsKey(character) || _finalSources.ContainsKey(character)) return false;
                if (!client.TryAssignZone(request.ZoneId)) return false;
                if (!ZoneRouter.TryReserveSlot(node))
                {
                    client.ClearZoneIf(request.ZoneId);
                    return false;
                }
                client.SetZoneRoute(node.Seq, node.Session);
            }
            return await DispatchPreparedUnifiedEntryAsync(request, admission, reserved, node.Session, ct).ConfigureAwait(false);
        }
        finally
        {
            // Only an unpromoted restore can use early cancellation.
            // A promoted entry may have activated: retain its fences on uncertainty.
            if (_earlyUnifiedRestores.TryGetValue(admission.ReservationId, out var early) &&
                ReferenceEquals(early.Admission, admission) && early.Reserved == reserved)
            {
                lock (client.ZoneLock)
                {
                    if (!_unifiedEntries.ContainsKey(character) && !client.IsEnterConfirmed &&
                        client.ZoneId == request.ZoneId && client.ZoneSeq == node.Seq &&
                        ReferenceEquals(client.GetZoneSession(), node.Session) && client.ClearZoneIf(request.ZoneId))
                        ZoneRouter.ReleaseSlot(node);
                    admission.RequestLeaveRetry();
                    QueueFailedEarlyRestore(early);
                }
            }
            else if (!admission.IsUnified)
            {
                // No restore was exposed. Redis may be released independently of
                // an ambiguous MySQL mutation; the retained account claim stays fenced.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    if (reserved != null && (!ReferenceEquals(store, _store) || store.IsFaulted ||
                        !await store.ReleaseUndispatchedOwnershipAsync(reserved, cleanup.Token).ConfigureAwait(false)))
                        LogThrottle.Warning("gw.unified-stage-release", 5000, "[Gateway] staging ownership release unconfirmed: {0}", character);
                    if (await admission.ReleaseUnclaimedAsync(cleanup.Token).ConfigureAwait(false) != ZoneAdmissionResult.Granted)
                        LogThrottle.Warning("gw.unified-stage-reservation", 5000, "[Gateway] staging reservation requires reconciliation: {0}", admission.ReservationId);
                }
                catch (Exception ex)
                {
                    LogThrottle.Warning("gw.unified-stage-cleanup", 5000, "[Gateway] staging cleanup failed: {0}", ex.GetType().Name);
                }
            }
            if (mutationAttempted && reserved == null)
                LogThrottle.Warning("gw.unified-stage-ownership", 5000, "[Gateway] staging ownership requires reconciliation: {0}, transfer={1}", character, transferId);
        }
    }
}
