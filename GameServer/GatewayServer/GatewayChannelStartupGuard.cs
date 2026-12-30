using System;
using Core.Util;
using Game.ZoneCommon;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

// Only a diagnostic shadow claim. The legacy DB-wide persistent guard must be held first.
// Never automatically release it or substitute it for a verified scoped recovery fence.
internal static class GatewayChannelStartupGuard
{
    // Existing shadow claims are never ignored by a new split-mode start.
    internal static bool TryVerifyNone(string connectionString)
    {
#if USE_MYSQL
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 10;
            cmd.CommandText = "SELECT COUNT(*) FROM gateway_channel_startup_guard";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return true;
            LogManager.Error("[ChannelStartupGuard] previous diagnostic claims require offline review.");
            return false;
        }
        catch (Exception ex)
        {
            LogManager.Error("[ChannelStartupGuard] inventory failed: {0}", ex.GetType().Name);
            return false;
        }
#else
        return false;
#endif
    }

    internal static bool TryClaim(string connectionString, TopologyScope scope)
    {
#if USE_MYSQL
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 10;
            cmd.CommandText = @"INSERT INTO gateway_channel_startup_guard
                (group_id,channel_id,gateway_id,owner_id,claimed_at)
                VALUES (@group,@channel,@gateway,@owner,UTC_TIMESTAMP(6))";
            cmd.Parameters.AddWithValue("@group", scope.GroupId);
            cmd.Parameters.AddWithValue("@channel", scope.ChannelId);
            cmd.Parameters.AddWithValue("@gateway", scope.GatewayId);
            cmd.Parameters.AddWithValue("@owner", Guid.NewGuid().ToString("N"));
            return cmd.ExecuteNonQuery() == 1;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            LogManager.Error("[ChannelStartupGuard] existing diagnostic claim; offline reconciliation required.");
            return false;
        }
        catch (Exception ex)
        {
            LogManager.Error("[ChannelStartupGuard] acquisition failed: {0}", ex.GetType().Name);
            return false;
        }
#else
        return false;
#endif
    }
}
