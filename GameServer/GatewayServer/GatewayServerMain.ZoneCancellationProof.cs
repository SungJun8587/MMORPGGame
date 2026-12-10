using System;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Caller retains cancellation barriers and has verified durable removal (or no dispatch).
    private async Task<bool> PersistZoneCancellationAsync(ZoneAdmissionBinding admission,
        PlayerOwnershipSnapshot reserved, CancellationToken ct)
    {
        var registry = _zoneRecoveryRegistry;
        var producer = _zoneRecoveryProducer;
        if (registry == null && producer == null) return true;
        if (registry == null || producer == null || !admission.IsClosed || reserved.SaveRevision != 0) return false;
        var id = admission.ReservationId;
        var identity = new RecoveryIdentity(id, producer.ServerId, producer.InstanceEpoch,
            producer.InstanceId, RecoveryKind.ZoneReservation, reserved.CharId, id,
            admission.WorldId, admission.ZoneId, admission.Generation, reserved.OwnershipEpoch, reserved.TransferId);
        return await registry.RecordCancelledRemovalAsync(producer, identity, ct).ConfigureAwait(false) &&
            ReferenceEquals(registry, _zoneRecoveryRegistry) && ReferenceEquals(producer, _zoneRecoveryProducer);
    }
}
