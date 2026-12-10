using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Configuration;
#if USE_MYSQL
using MySqlConnector;
#endif

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private bool ReportZoneReservations(GatewayOptions options)
    {
        if (!FeatureJson.Flag("GatewayServer.Features.json", "Recovery.EnableZoneReservationReport")) return true;
        var guard = _redisStartupGuard;
        if (guard == null || !uint.TryParse(FeatureJson.Text("GatewayServer.Features.json", "StartupGuard.WorldId"), out var world) || world == 0) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(guard.ShutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return ReportZoneReservationsAsync(options.MySqlConnectionString, guard.Redis, world, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            LogManager.Error("[ZoneRecoveryReport] failed: {0}", ex.GetType().Name);
            return false;
        }
    }

    private static async Task<bool> ReportZoneReservationsAsync(string connectionString, IRedisCommandSender redis, uint world, CancellationToken ct)
    {
#if USE_MYSQL
        var rows = new List<(Guid Id, uint Zone, Guid Generation)>();
        await using (var connection = new MySqlConnection(connectionString))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 5;
            cmd.CommandText = "SELECT recovery_id, owner_id, zone_id, zone_generation FROM gateway_recovery WHERE kind=2 AND world_id=@world AND recovery_phase=0 ORDER BY created_utc,recovery_id LIMIT 129";
            cmd.Parameters.AddWithValue("@world", world);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!Guid.TryParseExact(reader.GetString(0), "N", out var id) || id == Guid.Empty ||
                    reader.GetString(0) != reader.GetString(1) || reader.GetUInt32(2) == 0 ||
                    !Guid.TryParseExact(reader.GetString(3), "N", out var generation) || generation == Guid.Empty) return false;
                rows.Add((id, reader.GetUInt32(2), generation));
            }
        }
        if (rows.Count > 128) { LogManager.Warning("[ZoneRecoveryReport] inventory exceeds limit; inspect offline."); return false; }
        var counts = new Dictionary<ZoneReservationObservation, int>();
        foreach (var row in rows)
        {
            var manager = new RedisZoneAdmissionManager(redis, world, row.Zone, row.Generation);
            var state = await manager.ObserveReservationAsync(row.Id, ct).ConfigureAwait(false);
            if (state == ZoneReservationObservation.Unavailable) return false;
            counts.TryGetValue(state, out var count);
            counts[state] = count + 1;
        }
        foreach (var pair in counts) LogManager.Info("[ZoneRecoveryReport] state={0} count={1}", pair.Key, pair.Value);
        LogManager.Info("[ZoneRecoveryReport] records={0}; observation only; no removal proof or ownership changed.", rows.Count);
        return true;
#else
        await Task.CompletedTask;
        return false;
#endif
    }
}
