using System;
using Game.ZoneCommon;

namespace Game.GatewayServer;

// Local correlation only. Neither creates ownership nor authorizes activation.
internal sealed class AdmissionOwnershipBinding
{
    internal ZoneAdmissionBinding Admission { get; }
    internal OwnedSessionBinding Owned { get; }
    internal uint WorldId => Admission.WorldId;
    internal uint ZoneId => Admission.ZoneId;
    internal Guid Generation => Admission.Generation;
    internal Guid ReservationId => Admission.ReservationId;
    internal ulong SessionId { get; }
    internal ulong Character { get; }
    internal ulong OwnershipEpoch => Owned.Ownership.OwnershipEpoch;
    internal Guid TransferId => Owned.Ownership.TransferId;

    private AdmissionOwnershipBinding(ZoneAdmissionBinding admission, OwnedSessionBinding owned)
    {
        Admission = admission;
        Owned = owned;
        SessionId = admission.SessionId;
        Character = admission.Character;
    }

    internal static AdmissionOwnershipBinding? TryCreate(ZoneAdmissionBinding admission, OwnedSessionBinding owned)
    {
        var client = owned.AccountClient;
        if (client == null || admission.WorldId == 0 || admission.ZoneId == 0 ||
            admission.Generation == Guid.Empty || admission.ReservationId == Guid.Empty ||
            admission.SessionId == 0 || admission.Character == 0 ||
            admission.LeaveRequested || !admission.MatchesOwnershipSource(owned.Session) ||
            client.ClientSessionId != admission.SessionId || client.CharId != admission.Character ||
            owned.Ownership.CharId != admission.Character) return null;
        return new AdmissionOwnershipBinding(admission, owned);
    }

    // Correlation only. The caller must also check both current binding indexes.
    internal bool MatchesEntry(ZoneOwnedEnter entry) =>
        entry.ClientSessionId == SessionId && entry.CharId == Character &&
        entry.OwnershipEpoch == OwnershipEpoch && entry.TransferId == TransferId;

    internal bool MatchesEntryAck(GatewayZoneSession source, ZoneOwnedEnter expected,
        ZoneOwnedEnterAck ack, Guid generation, Guid reservation) =>
        !Admission.LeaveRequested && Admission.MatchesOwnershipSource(source) &&
        ReferenceEquals(source, Owned.Session) && generation == Generation &&
        reservation == ReservationId && MatchesEntry(expected) && ack.Matches(expected);

    // Evidence only; callers must separately verify current indexes and removal.
    internal bool MatchesCommittedFinal(GatewayZoneSession source, ZoneOwnedSave save) =>
        Admission.SessionId == SessionId && Admission.Character == Character &&
        Admission.LeaveRequested && Admission.MatchesOwnershipSource(source) &&
        Owned.IsCommittedFinal(source, save);
}
