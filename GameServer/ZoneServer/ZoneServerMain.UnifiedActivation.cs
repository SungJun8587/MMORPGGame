using System;
using Core.Net;
using Core.Redis;
using Core.Util;
using Game.ZoneCommon;

namespace Game.ZoneServer;

public sealed partial class ZoneServerMain
{
    // Zone control queue only. Intentionally not called until Gateway confirmation
    // and claimed cancellation/final-save recovery are implemented.
    private bool TryActivateUnifiedEntry(BattleZone zone, ZoneLinkSession source,
        ZoneOwnedEnter request, Guid generation, Guid reservation, AdmissionEntry entry)
    {
        if (!ReferenceEquals(_zone, zone) || generation != _zoneGeneration ||
            !AdmissionLink(source) || !_admissionEntries.TryGetValue(reservation, out var current) ||
            !ReferenceEquals(current, entry) || !entry.Unified || !entry.Claimed ||
            entry.ClaimUncertain || entry.Cancelled || entry.FinalRemovalFenced || !entry.RestoreAuthorized ||
            entry.RestoreValidationInFlight || entry.UnifiedAttempt == null || entry.UnifiedAttempt.IsCancelled ||
            entry.PreflightResult != ZoneAdmissionResult.Granted || entry.Session != request.ClientSessionId ||
            !MatchesUnifiedRestore(entry, source, request.CharId, request.OwnershipEpoch, request.TransferId)) return false;
        bool Respond(ZoneOwnedEnterAck ack) => AdmissionLink(source) &&
            source.Send(ZoneAdmissionPackets.BuildOwnedEnterAck(ack, generation, reservation));
        ulong session = request.ClientSessionId;
        try
        {
            if (entry.Activated)
                return _clientRoutes.TryGetValue(session, out var route) && ReferenceEquals(route, source) &&
                    zone.TryReplayOwnedEntry(request, source, Respond);
            if (entry.ActivationAttempted || _clientRoutes.ContainsKey(session)) return false;
            var authorization = new ZoneOwnedActivate { CharId = request.CharId, ClientSessionId = session,
                OwnershipEpoch = request.OwnershipEpoch, TransferId = request.TransferId };
            if (!zone.CanAcceptOwnedEntry(authorization, source, request.HeroId)) return false;
            entry.ActivationAttempted = true; // Sticky even if creation throws.
            _clientRoutes.Add(session, source);
            try { zone.HandleOwnedEnterCore(request, source, Respond); }
            finally
            {
                entry.Activated = zone.HasClientRoute(session, request.CharId);
                if (!entry.Activated) _clientRoutes.Remove(session);
            }
            return entry.Activated;
        }
        catch (Exception ex)
        {
            // Never release a claimed reservation on ambiguous activation.
            LogManager.Error("[Admission] unified activation fenced. charId={0}, error={1}", request.CharId, ex.GetType().Name);
            source.Disconnect(CloseReason.ProtocolError);
            return false;
        }
    }
}
