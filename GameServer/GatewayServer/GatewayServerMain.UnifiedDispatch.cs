using System;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;
using Game.ZoneCommon;
using Game.Generated;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Staging only: caller owns enter attempt, route and early reservation.
    // An uncertain send must never be treated as a never-activated cancellation.
    private async Task<bool> DispatchPreparedUnifiedEntryAsync(ParkedEnter request,
        ZoneAdmissionBinding admission, PlayerOwnershipSnapshot reserved,
        GatewayZoneSession source, CancellationToken ct)
    {
        var client = request.Client;
        UnifiedPending? pending = null;
        byte[] packet;
        try
        {
            lock (client.ZoneLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!_ownedBindings.TryGetExact(source, reserved, client, out var owned) || owned == null)
                    return false;
                var entry = new ZoneOwnedEnter { CharId = reserved.CharId,
                    ClientSessionId = client.ClientSessionId, OwnershipEpoch = reserved.OwnershipEpoch,
                    TransferId = reserved.TransferId, HeroId = request.HeroId };
                if (client.CharName.Length != 0 && !source.SendPacket(new ZoneCharName { CharId = reserved.CharId, Name = client.CharName }))
                    return false;
                var prepared = PrepareUnifiedAdmission(client, admission, owned, entry);
                if (prepared == null || !_unifiedEntries.TryGetValue(entry.CharId, out var found) ||
                    !ReferenceEquals(found.Binding.Owned, owned)) return false;
                pending = found;
                packet = prepared;
                if (!source.Send(packet))
                    return RecoverFailedUnifiedDispatch(request, admission, reserved, source, pending);
            }
            try { if (await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)) return true;
                return RecoverFailedUnifiedDispatch(request, admission, reserved, source, pending); }
            catch (TimeoutException)
            {
                lock (client.ZoneLock)
                {
                    if (!pending.Result.Task.IsCompleted && !admission.LeaveRequested &&
                        IsCurrentEnterClient(client, reserved.CharId) && IsOwnedExchangeLink(source) &&
                        ReferenceEquals(client.GetZoneSession(), source) && source.Node != null &&
                        admission.MatchesNode(source.Node) && _ownedBindings.IsCurrent(pending.Binding.Owned) &&
                        _unifiedEntries.TryGetValue(reserved.CharId, out var current) && ReferenceEquals(current, pending))
                        if (!source.Send(packet))
                            return RecoverFailedUnifiedDispatch(request, admission, reserved, source, pending);
                }
                if (await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false)) return true;
                return RecoverFailedUnifiedDispatch(request, admission, reserved, source, pending);
            }
        }
        catch (Exception ex)
        {
            if (pending == null) throw; // early restore coordinator owns cleanup
            Core.Util.LogThrottle.Warning("gw.unified-dispatch", 5000,
                "[Gateway] unified dispatch failed: {0}", ex.GetType().Name);
            return RecoverFailedUnifiedDispatch(request, admission, reserved, source, pending);
        }
    }

    private bool RecoverFailedUnifiedDispatch(ParkedEnter request, ZoneAdmissionBinding admission,
        PlayerOwnershipSnapshot reserved, GatewayZoneSession source, UnifiedPending pending)
    {
        var client = request.Client;
        // Serialize with confirmation and disconnect. An uncertain entry may
        // already be active: detach through the normal final-save fence.
        lock (client.ZoneLock)
        {
            if (pending.Result.Task.IsCompletedSuccessfully && pending.Result.Task.Result)
                return true;
            if (!client.IsEnterConfirmed &&
                IsCurrentEnterClient(client, reserved.CharId) &&
                client.ZoneId == admission.ZoneId && source.Node != null &&
                client.ZoneSeq == source.Node.Seq &&
                ReferenceEquals(client.GetZoneSession(), source) &&
                admission.MatchesNode(source.Node) &&
                _ownedBindings.IsCurrent(pending.Binding.Owned) &&
                _unifiedEntries.TryGetValue(reserved.CharId, out var current) &&
                ReferenceEquals(current, pending) &&
                _admissionCharacters.TryGetValue(reserved.CharId, out var byChar) &&
                ReferenceEquals(byChar, admission) &&
                _admissionBindings.TryGetValue(admission.ReservationId, out var byId) &&
                ReferenceEquals(byId, admission))
            {
                pending.Result.TrySetResult(false);
                // Detach fences before sending leave. A send exception must not undo the fence.
                try { DetachFromZone(client); }
                catch (Exception ex)
                {
                    Core.Util.LogThrottle.Warning("gw.unified-detach", 5000,
                        "[Gateway] unified detach failed: {0}", ex.GetType().Name);
                }
                if (IsCurrentEnterClient(client, reserved.CharId))
                    SendEnterZoneRes(client, GatewayResult.ZoneError, request.ZoneId, 0, 0);
            }
            return false;
        }
    }
}
