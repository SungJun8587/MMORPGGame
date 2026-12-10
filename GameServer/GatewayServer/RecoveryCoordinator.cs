using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Util;
using Game.Configuration;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

// Inventory only: never infer liveness or permission to release from an epoch.
internal static class RecoveryCoordinator
{
    internal static bool TryReport(string connectionString)
    {
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.EnableStartupReport")) return true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return ReportAsync(connectionString, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogManager.Error("[RecoveryReport] inventory failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    private static async Task<bool> ReportAsync(string connectionString, CancellationToken ct)
    {
#if USE_MYSQL
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 10;
        // Single statement snapshot. Aggregate rather than load unbounded records.
        command.CommandText = @"SELECT generation_status, kind, recovery_phase, sql_status, COUNT(*)
FROM (
 SELECT r.kind, r.recovery_phase,
 CASE WHEN p.server_id IS NULL THEN 'UNKNOWN_PRODUCER'
      WHEN p.instance_epoch=r.instance_epoch AND p.instance_id=r.instance_id THEN 'CURRENT_IDENTITY'
      WHEN p.instance_epoch>r.instance_epoch THEN 'OLDER_EPOCH'
      ELSE 'IDENTITY_MISMATCH' END AS generation_status,
 CASE WHEN r.kind=1 THEN CASE
       WHEN a.account_id IS NULL THEN 'OLD_SQL_OWNER_ABSENT'
       WHEN a.owner_id=r.owner_id THEN 'OLD_SQL_OWNER_PRESENT'
       ELSE 'DIFFERENT_SQL_OWNER' END
      WHEN r.kind=2 THEN CASE
       WHEN o.char_id IS NULL THEN 'OWNERSHIP_MISSING'
       WHEN o.ownership_epoch<r.ownership_epoch THEN 'INTENT_AHEAD_OF_SQL'
       WHEN o.ownership_epoch>r.ownership_epoch THEN 'NEWER_SQL_EPOCH'
       WHEN o.transfer_id<>r.transfer_id THEN 'TRANSFER_MISMATCH'
       WHEN o.phase=0 THEN 'EXACT_RELEASED'
       WHEN o.phase IN (1,2,3,4) THEN 'EXACT_NON_RELEASED'
       ELSE 'UNKNOWN_OWNERSHIP_PHASE' END
      ELSE 'UNKNOWN_KIND' END AS sql_status
 FROM gateway_recovery r
 LEFT JOIN producer_identity p ON p.server_id=r.server_id
 LEFT JOIN world_account_session a ON r.kind=1 AND a.account_id=r.subject_id
 LEFT JOIN player_ownership o ON r.kind=2 AND o.char_id=r.subject_id
) inventory GROUP BY generation_status,kind,recovery_phase,sql_status";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        long total = 0;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            long count = reader.GetInt64(4);
            total = checked(total + count);
            LogManager.Info("[RecoveryReport] generation={0} kind={1} phase={2} sql={3} count={4}",
                reader.GetString(0), reader.GetByte(1), reader.GetByte(2), reader.GetString(3), count);
        }
        LogManager.Info("[RecoveryReport] records={0}; Redis and Zone removal unverified; no ownership changed.", total);
        return true;
#else
        await Task.CompletedTask;
        LogManager.Error("[RecoveryReport] MySQL support required.");
        return false;
#endif
    }
}
