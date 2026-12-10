using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Game.Persistence;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private sealed class EarlyUnifiedRestore
    {
        internal readonly GatewayClientSession Client;
        internal readonly GatewayZoneSession Source;
        internal readonly ZoneAdmissionBinding Admission;
        internal readonly PlayerOwnershipSnapshot Reserved;
        internal int SendAttempted, Failed, Running, Attempts;
        internal long Next;
        internal bool LocalProof, RemovalProof;
        internal EarlyUnifiedRestore(GatewayClientSession client, GatewayZoneSession source,
            ZoneAdmissionBinding admission, PlayerOwnershipSnapshot reserved)
        { Client = client; Source = source; Admission = admission; Reserved = reserved; }
    }
    private readonly ConcurrentDictionary<Guid, EarlyUnifiedRestore> _earlyUnifiedRestores = new();

    // No automatic retirement: a failed restore can have changed MySQL or reached Zone.
    private bool TrackEarlyUnifiedRestore(GatewayClientSession client, GatewayZoneSession source,
        ZoneAdmissionBinding admission, PlayerOwnershipSnapshot reserved)
    {
        lock (client.ZoneLock)
        lock (_travelLock)
        {
            if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer ||
                !IsCurrentEnterClient(client, reserved.CharId) || client.ZoneId != 0 ||
                client.ClientSessionId == 0 || reserved.CharId == 0 || reserved.OwnershipEpoch == 0 ||
                reserved.TransferId == Guid.Empty || reserved.SaveRevision != 0 ||
                reserved.Phase != PlayerOwnershipPhase.Reserved || source.Node == null ||
                !admission.MatchesNode(source.Node) || !IsOwnedExchangeLink(source) ||
                _savePending.ContainsKey(reserved.CharId) || !_admissionCharacters.TryAdd(reserved.CharId, admission)) return false;
            if (!admission.TryFenceEarlyUnifiedRestore(client.ClientSessionId, reserved.CharId))
            {
                _admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(reserved.CharId, admission));
                return false;
            }
            // From here on never remove the character barrier on failure.
            if (!TrackAdmission(admission)) return false;
            return _earlyUnifiedRestores.TryAdd(admission.ReservationId, new(client, source, admission, reserved));
        }
    }

    private bool MarkEarlyUnifiedRestoreSent(ZoneAdmissionBinding admission, PlayerOwnershipSnapshot reserved)
    {
        if (!_earlyUnifiedRestores.TryGetValue(admission.ReservationId, out var early) ||
            !ReferenceEquals(early.Admission, admission) || early.Reserved != reserved || admission.LeaveRequested) return false;
        return Interlocked.CompareExchange(ref early.SendAttempted, 1, 0) == 0;
    }
}
