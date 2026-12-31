using Core.Redis;
using System.Net;
using Game.GatewayServer;
using Game.Persistence;
using Game.Persistence.MySql;
using MySqlConnector;

// Run only after the existing Persistence.MySql.Tests has migrated a dedicated DB.
internal static class Program
{
    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine("PASS: " + name);
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var cs = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CORE_DATA_TEST_DB") ?? "");
            if (!IPAddress.TryParse(cs.Server, out var ip) || !IPAddress.IsLoopback(ip) ||
                !cs.Database.StartsWith("mmorpg_recovery_test_", StringComparison.Ordinal) ||
                cs.Database.Length <= "mmorpg_recovery_test_".Length || cs.UserID != "recovery_test")
                throw new InvalidOperationException("Dedicated loopback recovery test DB required.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var ct = timeout.Token;
            await using var db = new MySqlConnection(cs.ConnectionString);
            await db.OpenAsync(ct);
            async Task<long> Sql(string sql, params (string, object)[] args)
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandTimeout = 5; cmd.CommandText = sql;
                foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            }
            async Task Exec(string sql, params (string, object)[] args)
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandTimeout = 5; cmd.CommandText = sql;
                foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            if (args.Length != 0)
            {
                if (args.Length != 1 || args[0] != "--startup-guard-only" || cs.Database != "mmorpg_recovery_test_guard" || cs.Port != 23306)
                    throw new InvalidOperationException("Dedicated startup guard fixture required.");
                if (await Sql("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE()") != 0)
                    throw new InvalidOperationException("Startup guard fixture must be empty.");
                string? schema = null;
                for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
                {
                    string candidate = Path.Combine(dir, "DatabaseMigrator", "Schema", "Game");
                    if (Directory.Exists(candidate)) { schema = candidate; break; }
                }
                if (schema == null) throw new DirectoryNotFoundException("Game schema not found.");
                using var admin = new Core.Data.MySqlDb(cs.ConnectionString, null,
                    new Core.Data.DbMetrics(new Core.Util.MetricRegistry(), 0, null, "guard_test"));
                Check(await Core.Data.MigrationRunner.MigrateAsync(admin, schema, ct) == Directory.GetFiles(schema, "*.sql").Length, "guard fixture schema applied");
                Check(GatewayStartupGuard.TryClaim(cs.ConnectionString, out var first) && first != Guid.Empty, "clean guard acquired");
                Check(GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, first), "current startup owner verified");
                Check(!GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, Guid.Empty), "empty startup owner verification denied");
                Check(!GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, Guid.NewGuid()), "wrong startup owner verification denied");
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, false), "missing fence assertion denied on clean DB");
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, Guid.NewGuid(), true), "wrong owner denied on clean DB");
                await Exec("INSERT INTO gateway_channel_startup_guard(group_id,channel_id,gateway_id,owner_id,claimed_at) VALUES(1,2,102,@o,UTC_TIMESTAMP(6))", ("@o", first.ToString("N")));
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, true), "channel guard blocks release");
                await Exec("DELETE FROM gateway_channel_startup_guard WHERE group_id=1 AND channel_id=2 AND owner_id=@o", ("@o", first.ToString("N")));
                var journalId = Guid.NewGuid().ToString("N");
                await Exec("INSERT INTO player_journal_receipt(operation_id,char_id,hash_version,payload_hash) VALUES(@id,1,1,@hash)", ("@id", journalId), ("@hash", new byte[32]));
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, true), "unacknowledged journal receipt blocks guard release");
                Check(GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, first), "journal blocker preserves guard owner");
                await Exec("DELETE FROM player_journal_receipt WHERE operation_id=@id", ("@id", journalId));
                var diagnosticServer = Guid.NewGuid().ToString("N");
                await Exec("INSERT INTO gateway_diagnostic_run(server_id,instance_epoch,instance_id,group_id,channel_id,gateway_id,bound_utc) VALUES(@s,1,@i,1,1,101,UTC_TIMESTAMP(6))", ("@s", diagnosticServer), ("@i", Guid.NewGuid().ToString("N")));
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, true), "unmapped diagnostic provenance blocks guard release");
                Check(GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, first), "diagnostic blocker preserves guard owner");
                await Exec("DELETE FROM gateway_diagnostic_run WHERE server_id=@s", ("@s", diagnosticServer));
                Check(GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, true), "clean offline guard release succeeds");
                Check(await Sql("SELECT COUNT(*) FROM gateway_startup_guard") == 0, "released guard absent");
                Check(!GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, first), "released owner verification denied");
                Check(GatewayStartupGuard.TryClaim(cs.ConnectionString, out var second) && second != Guid.Empty && second != first, "guard reacquired with new owner");
                Check(!GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, first), "replaced owner verification denied");
                Check(GatewayStartupGuard.IsCurrentOwner(cs.ConnectionString, second), "replacement owner verified");
                Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, first, true), "stale owner cannot release replacement");
                Check(await Sql("SELECT COUNT(*) FROM gateway_startup_guard WHERE owner_id=@o", ("@o", second.ToString("N"))) == 1, "replacement guard preserved");
                Check(GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, second, true), "replacement owner releases clean guard");
                Console.WriteLine("Startup guard fixture checks passed.");
                return 0;
            }
            using var store = new MySqlPlayerStore(cs.ConnectionString);
            var p = await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Producer provision failed");
            var registry = new DurableRecoveryRegistry(cs.ConnectionString);
            ulong account = (ulong)Random.Shared.NextInt64(1L << 50, 1L << 60);
            ulong character = account + 1;
            var owner = Guid.NewGuid();
            var a = new RecoveryIdentity(owner, p.ServerId, p.InstanceEpoch, p.InstanceId,
                RecoveryKind.AccountRelease, account, owner, 1, 0, Guid.Empty, 0, Guid.Empty);
            var other = Guid.NewGuid();
            var duplicate = a with { RecoveryId = other, OwnerId = other };
            var contenders = new[] { a, duplicate }.Concat(Enumerable.Range(0, 14).Select(_ =>
            {
                var id = Guid.NewGuid();
                return a with { RecoveryId = id, OwnerId = id };
            })).ToArray();
            var claims = await Task.WhenAll(contenders.Select(item =>
                registry.ClaimAccountWithEvidenceAsync(p, item, "", ct)));
            Check(claims.Count(x => x) == 1, "exactly one of 16 account claims wins");
            var loser = contenders[Array.FindIndex(claims, x => !x)];
            a = contenders[Array.FindIndex(claims, x => x)];
            foreach (var rejected in contenders.Where(item => item != a))
                Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id", ("@id", rejected.RecoveryId.ToString("N"))) == 0, "rejected contender leaves no evidence");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id", ("@id", loser.RecoveryId.ToString("N"))) == 0, "losing claim rolls back evidence");
            var id = Guid.NewGuid();
            var z = new RecoveryIdentity(id, p.ServerId, p.InstanceEpoch, p.InstanceId,
                RecoveryKind.ZoneReservation, character, id, 1, 1, Guid.NewGuid(), 1, Guid.NewGuid());
            Check(!await registry.RecordAsync(p, z, ct, account, a.RecoveryId), "unexposed account cannot link");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id", ("@id", id.ToString("N"))) == 0, "failed link rolls back zone intent");
            var attempt = Guid.NewGuid();
            Check(await registry.MarkAccountExposureAsync(p, a, character, ct, attempt), "exposure recorded");
            Check(await registry.MarkAccountExposureAsync(p, a, character, ct), "exposure replay");
            Check(!await registry.RecordAsync(p, z, ct, account, loser.RecoveryId), "wrong owner rejected");
            Check(await registry.SetEntryDispatchAsync(p, attempt, character, true, ct), "arm first attempt");
            Check(!await registry.SetEntryDispatchAsync(p, attempt, character, false, ct), "armed cannot close");
            Check(await registry.RecordAsync(p, z, ct, account, a.RecoveryId, attempt, 500UL), "exact owner linked");
            Check(await registry.RecordAsync(p, z, ct, account, a.RecoveryId, attempt, 500UL), "exact link replay");
            Check(!await registry.RecordAsync(p, z, ct, account, a.RecoveryId, attempt, 501UL), "wrong session rejected");
            Check(!await registry.RecordAsync(p, z, ct, account, a.RecoveryId, attempt), "session omission rejected");
            Check(!await registry.RecordAsync(p, z, ct, account), "owner omission rejected");
            Check(!await registry.RecordCancelledRemovalAsync(p, z, ct), "missing ownership rejects cancellation");
            Check(!await registry.RecordFinalRemovalAsync(p, z, 1, ct), "missing receipt rejects final");
            // Synthetic released ownership fixture: tests registry contract, not Zone ACK authenticity.
            await Exec("INSERT INTO player_ownership(char_id,ownership_epoch,transfer_id,phase) VALUES(@c,1,@t,0)", ("@c", character), ("@t", z.TransferId.ToString("N")));
            await Exec("INSERT INTO player_save_version(char_id,ownership_epoch,save_revision) VALUES(@c,1,0)", ("@c", character));
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct), "pending reservation blocks history");
            Check(await registry.RecordCancelledRemovalAsync(p, z, ct), "cancellation completed");
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct), "completed cancellation history");
            Check(await registry.RecordCancelledRemovalAsync(p, z, ct), "cancellation replay");
            Check(!await registry.RecordAsync(p, z, ct, account, a.RecoveryId), "completed reservation cannot reopen");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id AND recovery_phase=2 AND completed_utc IS NOT NULL AND zone_cancel_revision=0 AND zone_cancelled_utc IS NOT NULL", ("@id", id.ToString("N"))) == 1, "durable cancellation state");
            var finalId = Guid.NewGuid();
            var final = z with { RecoveryId = finalId, OwnerId = finalId, OwnershipEpoch = 2, TransferId = Guid.NewGuid() };
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "first attempt complete");
            var secondAttempt = Guid.NewGuid();
            Check(await registry.MarkAccountExposureAsync(p, a, character, ct, secondAttempt), "second attempt recorded");
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "unlinked second attempt blocks coverage");
            Check(!await registry.RecordAsync(p, final, ct, account, a.RecoveryId, attempt), "attempt cannot link twice");
            Check(await registry.SetEntryDispatchAsync(p, secondAttempt, character, true, ct), "arm second attempt");
            Check(await registry.RecordAsync(p, final, ct, account, a.RecoveryId, secondAttempt), "second reservation linked");
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct), "second pending reservation blocks history");
            await Exec("UPDATE player_ownership SET ownership_epoch=2,transfer_id=@t WHERE char_id=@c", ("@t", final.TransferId.ToString("N")), ("@c", character));
            await Exec("UPDATE player_save_version SET ownership_epoch=2,save_revision=1 WHERE char_id=@c", ("@c", character));
            await Exec("INSERT INTO player_final_save_receipt(char_id,ownership_epoch,transfer_id,save_revision,hash_version,payload_hash) VALUES(@c,2,@t,1,1,UNHEX(REPEAT('00',32)))", ("@c", character), ("@t", final.TransferId.ToString("N")));
            Check(await registry.RecordFinalRemovalAsync(p, final, 1, ct), "final completed with fixture receipt");
            Check(await registry.RecordFinalRemovalAsync(p, final, 1, ct), "final replay");
            Check(!await registry.RecordFinalRemovalAsync(p, final, 2, ct), "wrong revision rejected");
            Check(!await registry.RecordCancelledRemovalAsync(p, final, ct), "final/cancel conflict rejected");
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct), "all linked history complete");
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "all recorded attempts complete");
            var closedAttempt = Guid.NewGuid();
            Check(await registry.MarkAccountExposureAsync(p, a, character, ct, closedAttempt), "new undispatched attempt");
            Check(await registry.SetEntryDispatchAsync(p, closedAttempt, character, false, ct), "close before dispatch");
            Check(!await registry.SetEntryDispatchAsync(p, closedAttempt, character, true, ct), "closed cannot arm");
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "closed attempt counts as complete");
            var closedOther = Guid.NewGuid();
            Check(await registry.MarkAccountExposureAsync(p, a, character + 2, ct, closedOther), "other character attempt");
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "not armed blocks coverage");
            Check(await registry.SetEntryDispatchAsync(p, closedOther, character + 2, false, ct), "close other character");
            Check(await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "closed-only character covered");
            await Exec("UPDATE gateway_entry_attempt SET dispatch_state=NULL WHERE attempt_id=@id", ("@id", closedOther.ToString("N")));
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "unknown state blocks coverage");
            await Exec("UPDATE gateway_entry_attempt SET dispatch_state=2 WHERE attempt_id=@id", ("@id", closedOther.ToString("N")));
            Check(!await registry.ObserveExposedRecoveryPrerequisitesAsync(p, a, a.WorldId, null!, ct), "current epoch cannot be offline candidate");
            var hypothetical = new ProducerIdentity(p.ServerId, p.InstanceEpoch + 1, Guid.NewGuid());
            Check(!await registry.ObserveExposedRecoveryPrerequisitesAsync(hypothetical, a, a.WorldId, null!, ct), "unprovisioned producer rejected");
            Check(await registry.MarkAccountExposureAsync(p, a, character + 1, ct), "additional character intent");
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct, requireAttempts: true), "missing attempt blocks strict coverage");
            Check(!await registry.HasCompletedLinkedZoneHistoryAsync(a, ct), "missing character reservation blocks history");
            Check(await registry.ReleaseAccountSqlAsync(p, a, ct), "SQL-only account release after fixture completion");
            Check(await registry.UpdateAccountProofAsync(p, a, "", true, ct), "SQL-only completion");
            Check(await store.AdvanceProducerAsync(p.ServerId, p.InstanceEpoch, Guid.NewGuid(), ct) != null, "producer rotates");
            Check(!await registry.MarkAccountExposureAsync(p, a, character, ct), "stale producer rejected");
            // Competing provisioning authorities must not both advance the same generation.
            var fenceSeed = await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Fence fixture provision failed");
            var fenceCandidates = Enumerable.Range(0, 16).Select(_ => Guid.NewGuid()).ToArray();
            var fenceResults = await Task.WhenAll(fenceCandidates.Select(instance =>
                store.AdvanceProducerAsync(fenceSeed.ServerId, fenceSeed.InstanceEpoch, instance, ct)));
            Check(fenceResults.Count(result => result != null) == 1, "exactly one producer generation advance wins");
            var fenceWinner = fenceResults.Single(result => result != null)!;
            Check(fenceWinner.InstanceEpoch == fenceSeed.InstanceEpoch + 1, "producer epoch advances exactly once");
            Check(!await store.IsCurrentProducerAsync(fenceSeed, ct), "old producer generation fenced");
            Check(await store.IsCurrentProducerAsync(fenceWinner, ct), "winning producer remains current");
            Check(await store.AdvanceProducerAsync(fenceSeed.ServerId, fenceSeed.InstanceEpoch, fenceWinner.InstanceId, ct) == fenceWinner,
                "winning generation retry is idempotent");
            Check(await store.AdvanceProducerAsync(fenceSeed.ServerId, fenceSeed.InstanceEpoch, Guid.NewGuid(), ct) == null,
                "stale generation cannot advance again");
            var fencedOwner = Guid.NewGuid();
            var fencedClaim = new RecoveryIdentity(fencedOwner, fenceSeed.ServerId, fenceSeed.InstanceEpoch, fenceSeed.InstanceId,
                RecoveryKind.AccountRelease, account + 1000, fencedOwner, 1, 0, Guid.Empty, 0, Guid.Empty);
            Check(!await registry.ClaimAccountWithEvidenceAsync(fenceSeed, fencedClaim, "", ct), "old producer cannot claim new account");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id", ("@id", fencedOwner.ToString("N"))) == 0,
                "fenced producer leaves no recovery evidence");
            Check(await Sql("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a", ("@a", fencedClaim.SubjectId)) == 0,
                "fenced producer leaves no account owner");
            var next = await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Tracked producer provision failed");
            var trackedOwner = Guid.NewGuid();
            var tracked = new RecoveryIdentity(trackedOwner, next.ServerId, next.InstanceEpoch, next.InstanceId,
                RecoveryKind.AccountRelease, account + 10, trackedOwner, 1, 0, Guid.Empty, 0, Guid.Empty);
            Check(await registry.ClaimAccountWithEvidenceAsync(next, tracked, "", ct, trackedWriter: true), "tracked acquisition");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id AND writer_coverage_version=1", ("@id", trackedOwner.ToString("N"))) == 1, "writer version persisted");
            Check(!await registry.MarkAccountExposureAsync(next, tracked, character, ct), "tracked exposure requires attempt");
            Check(await registry.MarkAccountExposureAsync(next, tracked, character, ct, Guid.NewGuid()), "tracked exposure with attempt");
            Check(!await registry.ReleaseExposedAccountOfflineAsync(next, tracked, tracked.WorldId, null!, false, ct), "external fence assertion required");
            Check(!await registry.ReleaseExposedAccountOfflineAsync(next, tracked, tracked.WorldId, null!, true, ct), "current producer cannot release offline");
            Check(await Sql("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a AND owner_id=@o", ("@a", tracked.SubjectId), ("@o", tracked.OwnerId.ToString("N"))) == 1, "rejected offline release preserves owner");
            // Isolated registry fixture: scripted Redis responses, not a real Redis/fencing test.
            var old = await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Offline fixture producer");
            var offlineId = Guid.NewGuid();
            var offline = new RecoveryIdentity(offlineId, old.ServerId, old.InstanceEpoch, old.InstanceId,
                RecoveryKind.AccountRelease, account + 20, offlineId, 1, 0, Guid.Empty, 0, Guid.Empty);
            Check(await registry.ClaimAccountWithEvidenceAsync(old, offline, Guid.NewGuid().ToString("N"), ct, trackedWriter: true), "offline fixture claim");
            var offlineAttempt = Guid.NewGuid();
            Check(await registry.MarkAccountExposureAsync(old, offline, character, ct, offlineAttempt), "offline fixture exposure");
            Check(await registry.SetEntryDispatchAsync(old, offlineAttempt, character, false, ct), "offline fixture closed");
            var current = await store.AdvanceProducerAsync(old.ServerId, old.InstanceEpoch, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Offline fixture rotation");
            var redis = new LeaseObservationSender { Result = 1 };
            Check(!await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "old lease blocks release");
            Check(!await registry.RecoverExposedBatchOfflineAsync(current, 1, redis, false, ct), "batch requires external fence assertion");
            Check(!await registry.RecoverExposedBatchOfflineAsync(current, 1, redis, true, ct), "batch stops on old lease");
            Check(await Sql("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a AND owner_id=@o", ("@a", offline.SubjectId), ("@o", offline.OwnerId.ToString("N"))) == 1, "blocked batch preserves owner");
            redis.RejectSend = true;
            Check(!await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "Redis send failure blocks release");
            Check(await Sql("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a AND owner_id=@o", ("@a", offline.SubjectId), ("@o", offline.OwnerId.ToString("N"))) == 1, "Redis failure preserves SQL owner");
            redis.RejectSend = false;
            redis.Result = 0;
            Check(await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "offline release commits");
            Check(await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "phase one retry succeeds");
            Check(await registry.RecoverExposedBatchOfflineAsync(current, 1, redis, true, ct), "batch resumes phase one replay");
            Check(await registry.RecoverExposedBatchOfflineAsync(current, 1, redis, true, ct), "empty batch retry");
            var replacement = Guid.NewGuid();
            await Exec("INSERT INTO world_account_session(account_id,owner_id) VALUES(@a,@o)", ("@a", offline.SubjectId), ("@o", replacement.ToString("N")));
            Check(await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "phase two retry succeeds");
            Check(await Sql("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a AND owner_id=@o", ("@a", offline.SubjectId), ("@o", replacement.ToString("N"))) == 1, "replacement owner preserved");
            redis.Result = 1;
            Check(!await registry.ReleaseExposedAccountOfflineAsync(current, offline, 1, redis, true, ct), "old lease blocks completed retry");
            // Exact batch boundary: 128 phase-one records must return success,
            // not a spurious failure after the last commit.
            var boundaryOld = await store.AdvanceProducerAsync(Guid.NewGuid(), 0, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Boundary producer");
            for (int i = 0; i < 128; i++)
            {
                var boundaryId = Guid.NewGuid();
                var item = new RecoveryIdentity(boundaryId, boundaryOld.ServerId, boundaryOld.InstanceEpoch,
                    boundaryOld.InstanceId, RecoveryKind.AccountRelease, account + 1000UL + (ulong)i,
                    boundaryId, 1, 0, Guid.Empty, 0, Guid.Empty);
                Check(await registry.ClaimAccountWithEvidenceAsync(boundaryOld, item, "", ct), "boundary claim");
                Check(await registry.ReleaseAccountSqlAsync(boundaryOld, item, ct), "boundary SQL release");
            }
            var boundaryCurrent = await store.AdvanceProducerAsync(boundaryOld.ServerId, boundaryOld.InstanceEpoch, Guid.NewGuid(), ct)
                ?? throw new InvalidOperationException("Boundary rotation");
            Check(await registry.ReplayReleasedAccountsAsync(boundaryCurrent, 1, redis, ct), "exact 128 replay succeeds");
            Check(await Sql("SELECT COUNT(*) FROM gateway_recovery WHERE server_id=@s AND recovery_phase=2", ("@s", boundaryOld.ServerId.ToString("N"))) == 128, "all boundary records completed");
            // This fixture deliberately retains an unresolved account owner.
            Check(GatewayStartupGuard.TryClaim(cs.ConnectionString, out var startupOwner) && startupOwner != Guid.Empty, "startup guard returns owner identity");
            Check(!GatewayStartupGuard.TryClaim(cs.ConnectionString, out var rejectedStartupOwner) && rejectedStartupOwner == Guid.Empty, "duplicate startup guard denied");
            Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, startupOwner, false), "startup release requires external fence assertion");
            Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, Guid.Empty, true), "empty startup owner denied");
            Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, Guid.NewGuid(), true), "wrong startup owner denied");
            Check(!GatewayStartupGuard.TryReleaseOffline(cs.ConnectionString, startupOwner, true), "unresolved SQL inventory blocks startup release");
            Check(await Sql("SELECT COUNT(*) FROM gateway_startup_guard WHERE id=1 AND owner_id=@o", ("@o", startupOwner.ToString("N"))) == 1, "blocked release preserves startup guard");
            Console.WriteLine("Recovery registry integration checks passed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL: " + ex.GetType().Name + ": " + ex.Message); return 1; }
    }
    private sealed class LeaseObservationSender : IRedisCommandSender
    {
        public short DefaultNodeId => 1;
        public long Result;
        public bool RejectSend;
        public bool SendCommand(IReadOnlyList<string> args, RedisCallback? callback)
        {
            if (RejectSend || args.Count != 5 || args[0] != "EVALSHA" || args[2] != "1" || !args[3].EndsWith(":lease", StringComparison.Ordinal)) return false;
            callback?.Invoke(new RedisValue { Type = RedisType.Integer, Int64Val = Result });
            return true;
        }
        public bool SendCommand(short nodeId, IReadOnlyList<string> args, RedisCallback? callback) => SendCommand(args, callback);
    }
}
