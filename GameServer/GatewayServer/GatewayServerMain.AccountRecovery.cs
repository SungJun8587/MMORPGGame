using System;
using System.Threading;
using Core.Util;
using Game.Persistence;
using Game.Configuration;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private DurableRecoveryRegistry? _accountRecoveryRegistry;
    private ProducerIdentity? _accountRecoveryProducer;
    private uint _accountRecoveryWorld;

    private bool RecoverNeverExposedAccounts(GatewayOptions options)
    {
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.EnableNeverExposedAccountReplay")) return true;
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.EnableReleasedAccountReplay") ||
            !FeatureJson.Flag("GatewayServer.Features.json", "Recovery.RequireNoPendingAccounts") ||
            !options.ProductionMode || _accountRecoveryRegistry == null || _accountRecoveryProducer == null ||
            _redisStartupGuard == null || !FeatureJson.Flag("GatewayServer.Features.json", "World.EnableRedisAccountClaims") ||
            !FeatureJson.Flag("GatewayServer.Features.json", "Recovery.OfflineFenceConfirmed")) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_redisStartupGuard.ShutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return _accountRecoveryRegistry.ReplayNeverExposedAccountsAsync(_accountRecoveryProducer,
                _accountRecoveryWorld, _redisStartupGuard.Redis, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogManager.Error("[NeverExposedRecovery] failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    private bool RecoverReleasedAccounts(GatewayOptions options)
    {
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.EnableReleasedAccountReplay")) return true;
        if (!options.ProductionMode || _accountRecoveryRegistry == null || _accountRecoveryProducer == null ||
            _redisStartupGuard == null || !FeatureJson.Flag("GatewayServer.Features.json", "World.EnableRedisAccountClaims") ||
            !FeatureJson.Flag("GatewayServer.Features.json", "Recovery.OfflineFenceConfirmed")) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_redisStartupGuard.ShutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return _accountRecoveryRegistry.ReplayReleasedAccountsAsync(_accountRecoveryProducer,
                _accountRecoveryWorld, _redisStartupGuard.Redis, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogManager.Error("[RecoveryReplay] failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    private bool VerifyPendingAccounts(GatewayOptions options)
    {
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.RequireNoPendingAccounts")) return true;
        if (!options.ProductionMode || _accountRecoveryRegistry == null || _accountRecoveryProducer == null ||
            !FeatureJson.Flag("GatewayServer.Features.json", "Recovery.OfflineFenceConfirmed")) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return _accountRecoveryRegistry.VerifyPendingAccountsAsync(_accountRecoveryProducer,
                _accountRecoveryWorld, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogManager.Error("[PendingRecovery] verification failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    // Provisioning is external and exclusive; never advance an epoch from a login path.
    private bool ConfigureAccountRecovery(GatewayOptions options)
    {
        _accountRecoveryRegistry = null;
        _accountRecoveryProducer = null;
        const string file = "GatewayServer.Features.json";
        if (Game.ZoneCommon.TopologyRuntime.GroupClaimDiagnosticEnabled)
        {
            var scope = Game.ZoneCommon.TopologyRuntime.Scope;
            if (scope == null || _worldAccountClaims == null || !_retainExposedClaims || _redisStartupGuard == null ||
                options.ProductionMode || _recoveryIntegrationMode || FeatureJson.Flag(file, "Recovery.EnableAccountRecording"))
                return false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_redisStartupGuard.ShutdownToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var registry = new DurableRecoveryRegistry(options.MySqlConnectionString, scope);
                var producer = registry.BindDiagnosticRunAsync(timeout.Token).GetAwaiter().GetResult();
                if (producer == null)
                {
                    LogManager.Error("[CFG12] missing, reused or invalid diagnostic producer; offline provisioning required.");
                    return false;
                }
                _accountRecoveryWorld = checked((uint)scope.GroupId);
                _accountRecoveryRegistry = registry;
                _accountRecoveryProducer = producer;
                _worldAccountClaims.ConfigureAcquisitionRecording(registry, producer, _accountRecoveryWorld);
                return true;
            }
            catch (Exception ex)
            {
                LogManager.Error("[CFG12] diagnostic producer binding uncertain: {0}; offline review required.", ex.GetType().Name);
                return false;
            }
        }
        if (!FeatureJson.Flag(file, "Recovery.EnableAccountRecording")) return true;
        if (_worldAccountClaims == null || !_retainExposedClaims || (!options.ProductionMode && !_recoveryIntegrationMode) ||
            !Guid.TryParseExact(FeatureJson.Text(file, "Recovery.ServerId"), "N", out var server) || server == Guid.Empty ||
            !Guid.TryParseExact(FeatureJson.Text(file, "Recovery.InstanceId"), "N", out var instance) || instance == Guid.Empty ||
            !ulong.TryParse(FeatureJson.Text(file, "Recovery.InstanceEpoch"), out var epoch) || epoch == 0 ||
            !uint.TryParse(FeatureJson.Text(file, "World.Id"), out var world) || world == 0)
        {
            LogManager.Error("[Recovery] invalid account recording configuration.");
            return false;
        }
        try
        {
            var producer = new ProducerIdentity(server, epoch, instance);
            var registry = new DurableRecoveryRegistry(options.MySqlConnectionString);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!registry.IsCurrentAsync(producer, timeout.Token).GetAwaiter().GetResult()) return false;
            _accountRecoveryWorld = world;
            _accountRecoveryRegistry = registry;
            _accountRecoveryProducer = producer;
            _worldAccountClaims.ConfigureAcquisitionRecording(registry, producer, world, _recoveryIntegrationMode);
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[Recovery] account recording startup failed: {0}", ex.GetType().Name);
            return false;
        }
    }
}
