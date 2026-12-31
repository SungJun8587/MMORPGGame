using System;
using System.Data;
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

    internal static bool IsConcurrentFixture(string connectionString, TopologyScope scope)
    {
#if USE_MYSQL
        var settings = new MySqlConnectionStringBuilder(connectionString);
        return settings.Server == "127.0.0.1" && settings.Port == 23306 && settings.UserID == "recovery_test" &&
            (scope.GroupId is 1 or 2) && scope.ChannelId >= 1 && scope.ChannelId <= (scope.GroupId == 1 ? 2 : 1) &&
            scope.GatewayId == scope.GroupId * 100 + scope.ChannelId &&
            settings.Database == $"cfg32_process_g{scope.GroupId}_cfg05_dev";
#else
        return false;
#endif
    }

    internal static bool TryClaim(string connectionString, TopologyScope scope, Guid guardOwner, bool concurrentFixture = false)
    {
        if (guardOwner == Guid.Empty || (concurrentFixture && !IsConcurrentFixture(connectionString, scope))) return false;
#if USE_MYSQL
        try
        {
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var tx = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandTimeout = 10;
            // Lock the exact DB-wide claim before creating the corresponding channel claim.
            cmd.CommandText = "SELECT owner_id FROM gateway_startup_guard WHERE id=1 AND owner_id=@owner FOR UPDATE";
            cmd.Parameters.AddWithValue("@owner", guardOwner.ToString("N"));
            if (!string.Equals(cmd.ExecuteScalar() as string, guardOwner.ToString("N"), StringComparison.Ordinal))
                return false;
            // Single-active by default. Exact disposable fixtures may share the group anchor.
            cmd.Parameters.AddWithValue("@group", scope.GroupId);
            cmd.Parameters.AddWithValue("@channel", scope.ChannelId);
            cmd.Parameters.AddWithValue("@gateway", scope.GatewayId);
            cmd.CommandText = concurrentFixture
                ? @"SELECT COUNT(*) FROM gateway_channel_startup_guard
                    WHERE owner_id<>@owner OR group_id<>@group OR channel_id=@channel
                    OR gateway_id<>group_id*100+channel_id OR channel_id NOT BETWEEN 1 AND IF(group_id=1,2,1)"
                : "SELECT COUNT(*) FROM gateway_channel_startup_guard";
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 0) return false;
            cmd.CommandText = @"INSERT INTO gateway_channel_startup_guard
                (group_id,channel_id,gateway_id,owner_id,claimed_at)
                VALUES (@group,@channel,@gateway,@owner,UTC_TIMESTAMP(6))";
            if (cmd.ExecuteNonQuery() != 1) return false;
            tx.Commit();
            return true;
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
