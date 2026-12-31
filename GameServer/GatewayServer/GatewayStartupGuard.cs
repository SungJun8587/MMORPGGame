using System;
using Core.Util;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

internal static class GatewayStartupGuard
{
    // Persistent claim, deliberately not a lease. Never expire or release automatically.
    public static bool TryClaim(string connectionString) => TryClaim(connectionString, out _);

    internal static bool TryClaim(string connectionString, out Guid claimedOwner)
    {
        claimedOwner = Guid.Empty;
#if USE_MYSQL
        Guid identity = Guid.NewGuid();
        string owner = identity.ToString("N");
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = "INSERT INTO gateway_startup_guard (id, owner_id, claimed_at) VALUES (1, @owner, UTC_TIMESTAMP(6))";
            command.Parameters.AddWithValue("@owner", owner);
            if (command.ExecuteNonQuery() != 1) return false;
            claimedOwner = identity;
            LogManager.Info("[GatewayStartupGuard] claimed owner={0}; manual recovery required before next start.", owner);
            return true;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            LogManager.Error("[GatewayStartupGuard] existing claim; stop all previous writers and verify recovery before clearing it.");
            return false;
        }
        catch (Exception ex)
        {
            LogManager.Error("[GatewayStartupGuard] claim failed: {0}; inspect database before retrying.", ex.GetType().Name);
            return false;
        }
#else
        LogManager.Error("[GatewayStartupGuard] MySQL support is required.");
        return false;
#endif
    }
    // Observation only: this does not fence concurrent external writers.
    internal static bool IsCurrentOwner(string connectionString, Guid expectedOwner)
    {
        if (expectedOwner == Guid.Empty) return false;
#if USE_MYSQL
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            command.CommandText = "SELECT COUNT(*) FROM gateway_startup_guard WHERE id=1 AND owner_id=@owner";
            command.Parameters.AddWithValue("@owner", expectedOwner.ToString("N"));
            return Convert.ToInt64(command.ExecuteScalar()) == 1;
        }
        catch (Exception ex)
        {
            LogManager.Error("[GatewayStartupGuard] owner verification failed: {0}", ex.GetType().Name);
            return false;
        }
#else
        return false;
#endif
    }

    // Offline primitive only. The caller must hold an external fence covering ALL
    // writers and verify Redis and journal evidence before asserting it. A bool
    // is not itself a fence. Never call from Dispose or a lease-expiry callback.
    internal static bool TryReleaseOffline(string connectionString, Guid expectedOwner, bool externalFenceVerified)
    {
        if (!externalFenceVerified || expectedOwner == Guid.Empty) return false;
#if USE_MYSQL
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 10;
            // Compare owner and inventory in one statement; external fencing is
            // still required because other writers need not lock this guard row.
            command.CommandText = @"DELETE FROM gateway_startup_guard
                WHERE id=1 AND owner_id=@owner
                AND NOT EXISTS (SELECT 1 FROM world_account_session)
                AND NOT EXISTS (SELECT 1 FROM player_ownership WHERE phase <> 0)
                AND NOT EXISTS (SELECT 1 FROM player_ownership o
                    LEFT JOIN player_save_version v ON v.char_id=o.char_id
                    LEFT JOIN players p ON p.char_id=o.char_id
                    WHERE v.char_id IS NULL OR p.char_id IS NULL
                       OR v.ownership_epoch <> o.ownership_epoch)
                AND NOT EXISTS (SELECT 1 FROM gateway_recovery WHERE recovery_phase <> 2)
                AND NOT EXISTS (SELECT 1 FROM player_journal_receipt)
                AND NOT EXISTS (SELECT 1 FROM gateway_diagnostic_run d
                    LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
                    LEFT JOIN producer_identity p ON p.server_id=d.server_id
                    WHERE s.server_id IS NULL OR s.group_id<>d.group_id
                       OR s.channel_id<>d.channel_id OR s.gateway_id<>d.gateway_id
                       OR p.server_id IS NULL OR p.instance_epoch<d.instance_epoch
                       OR (p.instance_epoch=d.instance_epoch AND p.instance_id<>d.instance_id))
                AND NOT EXISTS (SELECT 1 FROM gateway_channel_startup_guard)";
            command.Parameters.AddWithValue("@owner", expectedOwner.ToString("N"));
            if (command.ExecuteNonQuery() != 1)
            {
                LogManager.Error("[GatewayStartupGuard] offline release denied; owner or inventory mismatch.");
                return false;
            }
            LogManager.Info("[GatewayStartupGuard] offline claim released owner={0}", expectedOwner);
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[GatewayStartupGuard] offline release failed: {0}; verify database before retrying.", ex.GetType().Name);
            return false;
        }
#else
        return false;
#endif
    }
}
