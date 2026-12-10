using System;
using System.Net;
using Core.Util;
using Game.Configuration;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private bool _recoveryIntegrationMode;

    // Explicit test-only gate; never authorizes production or offline replay.
    private bool ConfigureRecoveryIntegrationMode(GatewayOptions options)
    {
        _recoveryIntegrationMode = false;
        const string file = "GatewayServer.Features.json";
        if (!FeatureJson.Flag(file, "Recovery.EnableIntegrationTestMode")) return true;
#if USE_MYSQL
        try
        {
            bool Loopback(string? value) => IPAddress.TryParse(value, out var ip) && IPAddress.IsLoopback(ip);
            var db = new MySqlConnectionStringBuilder(options.MySqlConnectionString);
            if (options.ProductionMode || !options.ExperimentalOwnershipTransfer || !options.RequireAccountAuth ||
                options.AdminCommands || options.PlayerStore != null || options.AccountStore != null ||
                !Loopback(options.ClientBindIp) || !Loopback(options.ZoneBindIp) ||
                !Loopback(db.Server) || !Loopback(FeatureJson.Text(file, "StartupGuard.Host")) ||
                !db.Database.StartsWith("mmorpg_recovery_test_", StringComparison.Ordinal) ||
                db.Database.Length <= "mmorpg_recovery_test_".Length ||
                options.ZoneAuthSecret.Length < 32 || options.AuthSecret.Length < 32 ||
                !string.IsNullOrEmpty(FeatureJson.Text(file, "Account.Endpoint")) ||
                !string.IsNullOrEmpty(FeatureJson.Text(file, "Account.GatewayKey")) ||
                !string.IsNullOrEmpty(options.PlayerJournalPath) ||
                !uint.TryParse(FeatureJson.Text(file, "StartupGuard.WorldId"), out var world) || world == 0 ||
                FeatureJson.Text(file, "World.Id") != world.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                FeatureJson.Text(file, "StartupGuard.WorldId") != FeatureJson.Text(file, "World.Id") ||
                !int.TryParse(FeatureJson.Text(file, "StartupGuard.DbIndex"), out var redisDb) || redisDb <= 0)
                return RejectIntegrationMode();
            foreach (string key in new[] { "StartupGuard.RedisEnabled", "World.EnableAccountClaims",
                "World.EnableRedisAccountClaims", "World.RetainExposedClaims", "World.EnableRedisAdmission",
                "Recovery.EnableAccountRecording", "Recovery.EnableZoneRecording" })
                if (!FeatureJson.Flag(file, key)) return RejectIntegrationMode();
            foreach (string key in new[] { "Recovery.EnableNeverExposedAccountReplay", "Recovery.EnableReleasedAccountReplay",
                "Recovery.RequireNoPendingAccounts", "Recovery.OfflineFenceConfirmed", "Recovery.RequireCleanStartup",
                "Account.TicketOnly" })
                if (FeatureJson.Flag(file, key)) return RejectIntegrationMode();
            _recoveryIntegrationMode = true;
            LogManager.Warning("[RecoveryIntegration] isolated test mode; not for production.");
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[RecoveryIntegration] invalid configuration: {0}", ex.GetType().Name);
            return false;
        }
#else
        return RejectIntegrationMode();
#endif
    }

    private static bool RejectIntegrationMode()
    {
        LogManager.Error("[RecoveryIntegration] isolated test prerequisites not satisfied.");
        return false;
    }
}
