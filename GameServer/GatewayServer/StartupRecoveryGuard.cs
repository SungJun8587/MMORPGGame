using System;
using Core.Util;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

// Read-only gate for an offline, externally fenced world. Not a distributed lock.
internal static class StartupRecoveryGuard
{
    public static bool TryVerify(string connectionString, bool requireCompletedRecovery = false)
    {
#if USE_MYSQL
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            LogManager.Error("[StartupRecovery] MySQL connection required.");
            return false;
        }
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = @"SELECT
                (SELECT COUNT(*) FROM world_account_session),
                (SELECT COUNT(*) FROM player_ownership WHERE phase <> 0),
                (SELECT COUNT(*) FROM player_ownership o
                 LEFT JOIN player_save_version v ON v.char_id=o.char_id
                 LEFT JOIN players p ON p.char_id=o.char_id
                 WHERE v.char_id IS NULL OR p.char_id IS NULL
                    OR v.ownership_epoch <> o.ownership_epoch)";
            if (requireCompletedRecovery)
                command.CommandText += @", (SELECT COUNT(*) FROM gateway_recovery WHERE recovery_phase <> 2)";
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return false;
            long accounts = reader.GetInt64(0), ownership = reader.GetInt64(1), inconsistent = reader.GetInt64(2);
            long pendingRecovery = requireCompletedRecovery ? reader.GetInt64(3) : 0;
            if (pendingRecovery != 0)
                LogManager.Error("[StartupRecovery] unresolved durable recovery records={0}", pendingRecovery);
            if (accounts != 0 || ownership != 0 || inconsistent != 0 || pendingRecovery != 0)
            {
                LogManager.Error("[StartupRecovery] blocked: accountClaims={0}, nonReleased={1}, inconsistent={2}; offline review required.", accounts, ownership, inconsistent);
                return false;
            }
            LogManager.Info("[StartupRecovery] MySQL inventory clean; Redis and external fencing must be verified separately.");
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[StartupRecovery] inventory failed: {0}", ex.GetType().Name);
            return false;
        }
#else
        LogManager.Error("[StartupRecovery] MySQL support required.");
        return false;
#endif
    }
}
