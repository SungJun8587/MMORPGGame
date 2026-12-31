using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Configuration;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private DurableRecoveryRegistry? _zoneRecoveryRegistry;
    private ProducerIdentity? _zoneRecoveryProducer;

    private bool ConfigureZoneRecovery(GatewayOptions options)
    {
        _zoneRecoveryRegistry = null;
        _zoneRecoveryProducer = null;
        const string file = "GatewayServer.Features.json";
        if (!FeatureJson.Flag(file, "Recovery.EnableZoneRecording")) return true;
        if (options.ProductionMode || !_distributedAdmission || !options.ExperimentalOwnershipTransfer ||
            !Guid.TryParseExact(FeatureJson.Text(file, "Recovery.ServerId"), "N", out var server) || server == Guid.Empty ||
            !Guid.TryParseExact(FeatureJson.Text(file, "Recovery.InstanceId"), "N", out var instance) || instance == Guid.Empty ||
            !ulong.TryParse(FeatureJson.Text(file, "Recovery.InstanceEpoch"), out var epoch) || epoch == 0)
        {
            LogManager.Error("[Recovery] zone recording requires experimental admission and provisioned identity.");
            return false;
        }
        try
        {
            var producer = new ProducerIdentity(server, epoch, instance);
            var registry = new DurableRecoveryRegistry(options.MySqlConnectionString);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!registry.IsCurrentAsync(producer, timeout.Token).GetAwaiter().GetResult()) return false;
            _zoneRecoveryProducer = producer;
            _zoneRecoveryRegistry = registry;
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[Recovery] zone recording startup failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    // Read-only admission check, not a distributed write fence. Never rotate an
    // administrative producer generation from the runtime startup path.
    private bool VerifyWriterAdmission(string stage)
    {
        try
        {
            var guard = _redisStartupGuard;
            if ((TopologyRuntime.SplitAccountEnabled && guard == null) || (guard != null && !guard.IsLocallyValid))
                throw new InvalidOperationException("Startup lease is missing or no longer locally valid.");
            var account = _accountRecoveryProducer;
            var zone = _zoneRecoveryProducer;
            if (TopologyRuntime.GroupClaimDiagnosticEnabled &&
                (account == null || _accountRecoveryRegistry == null || _startupGuardOwner == Guid.Empty))
                throw new InvalidOperationException("Diagnostic producer/guard binding is missing.");
            if ((account == null) != (_accountRecoveryRegistry == null) ||
                (zone == null) != (_zoneRecoveryRegistry == null) ||
                (account != null && zone != null && account != zone))
                throw new InvalidOperationException("Recovery producer binding mismatch.");
            using var timeout = guard == null ? new CancellationTokenSource() :
                CancellationTokenSource.CreateLinkedTokenSource(guard.ShutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            if (account != null && !_accountRecoveryRegistry!.IsCurrentAsync(account, timeout.Token).GetAwaiter().GetResult())
                throw new InvalidOperationException("Account producer is stale.");
            if (zone != null && !_zoneRecoveryRegistry!.IsCurrentAsync(zone, timeout.Token).GetAwaiter().GetResult())
                throw new InvalidOperationException("Zone recovery producer is stale.");
            if (guard != null && !guard.IsLocallyValid)
                throw new InvalidOperationException("Startup lease expired during verification.");
            if (stage == "shutdown")
            {
                _shutdownAccountProducerVerified = account != null;
                _shutdownZoneProducerVerified = zone != null;
                _shutdownRedisLeaseVerified = guard != null;
            }
            LogManager.Info("[WriterAdmission] {0}: accountProducer={1}, zoneProducer={2}, redisLease={3}; external fence not verified.",
                stage, account != null, zone != null, guard != null);
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[WriterAdmission] {0} verification denied: {1}", stage, ex.GetType().Name);
            return false;
        }
    }

    private async Task<bool> RecordZoneRecoveryIntentAsync(GatewayClientSession client, ZoneAdmissionBinding admission,
        PlayerOwnershipSnapshot released, Guid transferId, CancellationToken ct, Guid entryAttemptId)
    {
        var registry = _zoneRecoveryRegistry;
        var producer = _zoneRecoveryProducer;
        if (registry == null && producer == null) return true;
        if (registry == null || producer == null || released.Phase != PlayerOwnershipPhase.Released ||
            admission.WorldId != _admissionWorld || admission.LeaveRequested) return false;
        var account = client.AccountId;
        if (account == 0 || !IsCurrentEnterClient(client, released.CharId)) return false;
        Guid? accountRecoveryId = null;
        var accountProducer = _accountRecoveryProducer;
        if (_accountRecoveryRegistry != null || accountProducer != null)
        {
            if (_accountRecoveryRegistry == null || accountProducer != producer ||
                _accountRecoveryWorld != admission.WorldId) return false;
            lock (_accountSessionLock)
            {
                if (client.AccountId != account || !_worldClaimOwners.TryGetValue(client, out var owner) ||
                    owner == Guid.Empty) return false;
                accountRecoveryId = owner;
            }
        }
        var evidence = new RecoveryIdentity(admission.ReservationId, producer.ServerId,
            producer.InstanceEpoch, producer.InstanceId, RecoveryKind.ZoneReservation,
            released.CharId, admission.ReservationId, admission.WorldId, admission.ZoneId,
            admission.Generation, checked(released.OwnershipEpoch + 1), transferId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        if (!await registry.RecordAsync(producer, evidence, timeout.Token, account, accountRecoveryId, accountRecoveryId.HasValue ? entryAttemptId : null, client.ClientSessionId).ConfigureAwait(false)) return false;
        lock (_accountSessionLock)
        {
            if (accountRecoveryId.HasValue && (!_worldClaimOwners.TryGetValue(client, out var owner) ||
                owner != accountRecoveryId.Value)) return false;
            return client.AccountId == account && IsCurrentEnterClient(client, released.CharId);
        }
    }
}
