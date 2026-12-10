using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Scheduled only after exact final cleanup ACK and local retirement checks.
    private async Task PersistZoneFinalRemovalAsync(AdmissionOwnershipBinding binding, ulong revision)
    {
        var id = binding.ReservationId;
        try
        {
            var registry = _zoneRecoveryRegistry;
            var producer = _zoneRecoveryProducer;
            if (registry == null || producer == null) return;
            var identity = new RecoveryIdentity(id, producer.ServerId, producer.InstanceEpoch,
                producer.InstanceId, RecoveryKind.ZoneReservation, binding.Character, id,
                binding.WorldId, binding.ZoneId, binding.Generation, binding.OwnershipEpoch, binding.TransferId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await registry.RecordFinalRemovalAsync(producer, identity, revision, timeout.Token).ConfigureAwait(false)) return;
            lock (_travelLock)
            {
                if (ReferenceEquals(registry, _zoneRecoveryRegistry) && ReferenceEquals(producer, _zoneRecoveryProducer) &&
                    _unifiedFinalReleased.TryGetValue(id, out var current) && ReferenceEquals(current, binding) &&
                    _unifiedFinalCleanupConfirmed.Contains(id) && _unifiedFinalAckPending.TryGetValue(id, out var ack) &&
                    ack.SaveRevision == revision) _zoneProofPersisted.Add(id);
            }
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("gw.zone-removal-proof", 5000, "[Recovery] final removal evidence failed: {0}", ex.GetType().Name);
        }
        finally { lock (_travelLock) _zoneProofInFlight.Remove(id); }
    }
}
