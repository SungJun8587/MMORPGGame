using Core.Redis;
using Core.Util;
using Game.GatewayServer;
using Game.Persistence;
using Game.ZoneCommon;
using MySqlConnector;

if (args.Length > 0 && (args[0] == "--process-init" || args[0] == "--process-rotate" || args[0] == "--process-anchor" || args[0] == "--process-rotate-concurrent" || args[0] == "--process-live-check"))
{
    await LiveProcessFixture.RunAsync(args);
    return;
}

// Explicitly isolated, pre-migrated DB. No automatic cleanup or production credentials.
var cs = Environment.GetEnvironmentVariable("CFG12_TEST_MYSQL");
if (string.IsNullOrWhiteSpace(cs))
    throw new InvalidOperationException("Set CFG12_TEST_MYSQL to a fresh cfg12_test_* database (001-044 applied).");
var builder = new MySqlConnectionStringBuilder(cs);
if (!builder.Database.StartsWith("cfg12_test_", StringComparison.Ordinal) || builder.Database.Length <= 11 ||
    !System.Net.IPAddress.TryParse(builder.Server, out var ip) || !System.Net.IPAddress.IsLoopback(ip) ||
    string.IsNullOrWhiteSpace(builder.UserID) || builder.UserID.Equals("root", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Only a dedicated loopback cfg12_test_* database and non-root user are permitted.");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = timeout.Token;
await using var db = new MySqlConnection(cs);
await db.OpenAsync(ct);
async Task<long> Scalar(string sql, params (string Name, object Value)[] args)
{
    await using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
}
async Task Exec(string sql, params (string Name, object Value)[] args)
{
    await using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
    if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new Exception("Unexpected affected rows");
}
// The existing recovery runner owns a disposable Compose DB. Auto schema setup
// is permitted only for its exact fixture identity and an empty database.
bool restartFixture = args.Length == 1 && args[0] == "--restart-fixture";
if (args.Length != 0)
{
    bool exactChannelFixture = args.Length == 1 && args[0] == "--initialize-fixture" &&
        builder.Database == "cfg12_test_channel";
    bool exactRestartFixture = restartFixture &&
        (builder.Database == "cfg12_test_restart_g1" || builder.Database == "cfg12_test_restart_g2");
    if ((!exactChannelFixture && !exactRestartFixture) ||
        builder.Server != "127.0.0.1" || builder.Port != 23306 || builder.UserID != "recovery_test")
        throw new InvalidOperationException("Dedicated channel fixture required for automatic schema setup.");
    if (await Scalar("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE()") != 0)
        throw new InvalidOperationException("Channel fixture must be empty.");
    string? schema = null;
    for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
    {
        var candidate = Path.Combine(dir,"DatabaseMigrator","Schema","Game");
        if (Directory.Exists(candidate)) { schema = candidate; break; }
    }
    if (schema == null) throw new DirectoryNotFoundException("Game schema not found.");
    using var admin = new Core.Data.MySqlDb(builder.ConnectionString,null,
        new Core.Data.DbMetrics(new Core.Util.MetricRegistry(),0,null,"channel_test"));
    int applied = await Core.Data.MigrationRunner.MigrateAsync(admin,schema,ct);
    if (applied != 44 || Directory.GetFiles(schema,"*.sql").Length != 44)
        throw new InvalidOperationException("Expected exactly 44 game fixture migrations.");
    Console.WriteLine("PASS: channel fixture schema applied");
}
int passed = 0;
void Check(bool value, string name)
{
    if (!value) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
    passed++;
}
foreach (var table in new[] { "producer_identity", "gateway_recovery_producer_scope", "gateway_diagnostic_run",
    "gateway_recovery", "world_account_session", "gateway_startup_guard", "gateway_channel_startup_guard" })
    if (await Scalar("SELECT COUNT(*) FROM " + table) != 0) throw new Exception("Test DB must be fresh: " + table);

if (restartFixture)
{
    await RunRestartFixtureAsync();
    Console.WriteLine($"PASS {passed} integrated restart fixture checks. No gameplay or managed DB writes.");
    return;
}

var scope = new TopologyScope(1,1,101);
var guardOwner = Guid.NewGuid();
Check(!GatewayChannelStartupGuard.TryClaim(cs,scope,guardOwner),"channel claim without DB-wide guard denied");
Check(GatewayStartupGuard.TryClaim(cs,out guardOwner)&&guardOwner!=Guid.Empty,"DB-wide guard acquired");
Check(!GatewayChannelStartupGuard.TryClaim(cs,scope,Guid.NewGuid()),"wrong DB-wide owner denied");
var registry = new DurableRecoveryRegistry(cs,scope,guardOwner);
Check(await registry.BindDiagnosticRunAsync(ct) == null,"missing producer mapping rejected");
var p = new ProducerIdentity(Guid.NewGuid(),1,Guid.NewGuid());
await Exec("INSERT INTO producer_identity(server_id,instance_epoch,instance_id) VALUES(@s,1,@i)",
    ("@s",p.ServerId.ToString("N")),("@i",p.InstanceId.ToString("N")));
await Exec("INSERT INTO gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id) VALUES(@s,1,1,101)",
    ("@s",p.ServerId.ToString("N")));
Check(await registry.BindDiagnosticRunAsync(ct) == null,"missing channel guard denies bind");
Check(!await registry.IsCurrentAsync(p,ct),"unbound diagnostic cannot pass admission");
Check(GatewayChannelStartupGuard.TryClaim(cs,scope,guardOwner),"matching channel guard acquired");
Check(!GatewayChannelStartupGuard.TryClaim(cs,scope,guardOwner),"duplicate channel claim denied");
Check(!GatewayChannelStartupGuard.TryClaim(cs,new TopologyScope(1,2,102),guardOwner),"second channel claim denied even with same DB-wide owner");
Check(await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard WHERE group_id=1 AND channel_id=1 AND gateway_id=101 AND owner_id=@o",("@o",guardOwner.ToString("N")))==1,"exact channel owner persisted");
var noOwner = new DurableRecoveryRegistry(cs,scope);
Check(await noOwner.BindDiagnosticRunAsync(ct) == null,"missing guard identity denies binding");
var wrongOwner = new DurableRecoveryRegistry(cs,scope,Guid.NewGuid());
Check(await wrongOwner.BindDiagnosticRunAsync(ct) == null,"wrong guard identity denies binding");
Check(await Scalar("SELECT COUNT(*) FROM gateway_diagnostic_run")==0,"failed binding does not consume epoch");
var other = new DurableRecoveryRegistry(cs,new TopologyScope(1,2,102),guardOwner);
Check(await other.BindDiagnosticRunAsync(ct) == null,"other channel cannot bind");
var concurrent = await Task.WhenAll(registry.BindDiagnosticRunAsync(ct),registry.BindDiagnosticRunAsync(ct));
Check(concurrent.Count(x=>x==p)==1&&concurrent.Count(x=>x==null)==1,"exactly one concurrent bind consumes the epoch");
Check(await Scalar("SELECT COUNT(*) FROM gateway_diagnostic_run")==1,"one diagnostic run row committed");
Check(await registry.IsCurrentAsync(p,ct),"exact bound producer passes admission");
Check(!await noOwner.IsCurrentAsync(p,ct),"ownerless admission denied");
Check(!await wrongOwner.IsCurrentAsync(p,ct),"wrong owner admission denied");
Check(await registry.BindDiagnosticRunAsync(ct) == null,"same epoch cannot bind twice");
RecoveryIdentity Identity(ulong account, uint world = 1)
{
    var owner = Guid.NewGuid();
    return new RecoveryIdentity(owner,p.ServerId,p.InstanceEpoch,p.InstanceId,RecoveryKind.AccountRelease,
        account,owner,world,0,Guid.Empty,0,Guid.Empty);
}
var a = Identity(123);
var b = Identity(123);
var token = Guid.NewGuid().ToString("N");
Check(!await registry.ClaimAccountWithEvidenceAsync(p,Identity(124,2),token,ct),"wrong group rejected");
Check(!await other.ClaimAccountWithEvidenceAsync(p,a,token,ct),"wrong channel rejected");
Check(!await registry.ClaimAccountWithEvidenceAsync(p,a,"",ct),"SQL-only claim rejected");
// Simulate unauthorized replacement in a dedicated fixture, then restore for the
// remaining registry tests. Never use these UPDATE statements on a managed DB.
await Exec("UPDATE gateway_startup_guard SET owner_id=@o WHERE id=1",("@o",Guid.NewGuid().ToString("N")));
Check(!await registry.IsCurrentAsync(p,ct),"replaced DB-wide guard denies admission");
Check(!await registry.ClaimAccountWithEvidenceAsync(p,a,token,ct),"replaced DB-wide guard denies claim");
await Exec("UPDATE gateway_startup_guard SET owner_id=@o WHERE id=1",("@o",guardOwner.ToString("N")));
await Exec("UPDATE gateway_channel_startup_guard SET owner_id=@o WHERE group_id=1 AND channel_id=1",("@o",Guid.NewGuid().ToString("N")));
Check(!await registry.IsCurrentAsync(p,ct),"replaced channel guard denies admission");
Check(!await registry.ClaimAccountWithEvidenceAsync(p,a,token,ct),"replaced channel guard denies claim");
Check(await Scalar("SELECT COUNT(*) FROM gateway_recovery")==0,"guard failures leave no evidence");
Check(await Scalar("SELECT COUNT(*) FROM world_account_session")==0,"guard failures leave no account claim");
await Exec("UPDATE gateway_channel_startup_guard SET owner_id=@o WHERE group_id=1 AND channel_id=1",("@o",guardOwner.ToString("N")));
Check(await registry.ClaimAccountWithEvidenceAsync(p,a,token,ct),"claim and evidence committed");
await Exec("UPDATE gateway_channel_startup_guard SET owner_id=@o WHERE group_id=1 AND channel_id=1",("@o",Guid.NewGuid().ToString("N")));
Check(!await registry.ReleaseAccountSqlAsync(p,a,ct,token),"replaced channel guard denies SQL release");
Check(!await registry.UpdateAccountProofAsync(p,a,token,false,ct),"replaced channel guard denies proof");
Check(await Scalar("SELECT COUNT(*) FROM world_account_session")==1,"guard failure preserves claim");
await Exec("UPDATE gateway_channel_startup_guard SET owner_id=@o WHERE group_id=1 AND channel_id=1",("@o",guardOwner.ToString("N")));

Check(!await registry.ClaimAccountWithEvidenceAsync(p,b,token,ct),"duplicate account rejected");
Check(await Scalar("SELECT COUNT(*) FROM gateway_recovery")==1,"duplicate evidence rolled back");
Check(await Scalar("SELECT COUNT(*) FROM world_account_session")==1,"exactly one claim");
Check(!await registry.RecordAsync(p,b,ct),"generic evidence cannot create diagnostic claim");
Check(!await registry.UpdateAccountProofAsync(p,a,Guid.NewGuid().ToString("N"),false,ct),"wrong Redis token rejected");
Check(!await registry.UpdateAccountProofAsync(p,a,token,true,ct),"completion before SQL release rejected");
Check(!await registry.ReleaseAccountSqlAsync(p,a,ct),"missing release token rejected");
Check(!await registry.ReleaseAccountSqlAsync(p,a,ct,Guid.NewGuid().ToString("N")),"wrong release token rejected");
Check(!await other.ReleaseAccountSqlAsync(p,a,ct,token),"other channel cannot release");
Check(!await registry.ReleaseAccountSqlAsync(p,b,ct,token),"wrong owner rejected");
await Exec("UPDATE gateway_recovery SET account_exposure=1 WHERE recovery_id=@id",("@id",a.RecoveryId.ToString("N")));
Check(!await registry.ReleaseAccountSqlAsync(p,a,ct,token),"exposed claim cannot use diagnostic release");
Check(!await registry.UpdateAccountProofAsync(p,a,token,false,ct),"exposed proof rejected");
await Exec("UPDATE gateway_recovery SET account_exposure=0 WHERE recovery_id=@id",("@id",a.RecoveryId.ToString("N")));
await Exec("UPDATE gateway_recovery_producer_scope SET channel_id=2 WHERE server_id=@s",("@s",p.ServerId.ToString("N")));
Check(!await registry.ReleaseAccountSqlAsync(p,a,ct,token),"mapping drift blocks release");
await Exec("UPDATE gateway_recovery_producer_scope SET channel_id=1 WHERE server_id=@s",("@s",p.ServerId.ToString("N")));
Check(await registry.ReleaseAccountSqlAsync(p,a,ct,token),"exact SQL release");
Check(await registry.ReleaseAccountSqlAsync(p,a,ct,token),"lost SQL reply retry");
Check(await Scalar("SELECT recovery_phase FROM gateway_recovery WHERE recovery_id=@id",("@id",a.RecoveryId.ToString("N")))==1,"SQL released phase retained");
var nextToken = Guid.NewGuid().ToString("N");
Check(await registry.ClaimAccountWithEvidenceAsync(p,b,nextToken,ct),"new owner on released account (SQL only test)");
Check(await registry.ReleaseAccountSqlAsync(p,a,ct,token),"old owner retry is idempotent");
Check(await Scalar("SELECT COUNT(*) FROM world_account_session WHERE owner_id=@o",("@o",b.OwnerId.ToString("N")))==1,"old release cannot delete new owner");
// This tests only registry phase transitions, not Redis verification; live worker must verify Redis first.
Check(await registry.UpdateAccountProofAsync(p,a,token,true,ct),"phase completion after simulated Redis proof");
await Exec("UPDATE producer_identity SET instance_epoch=2,instance_id=@i WHERE server_id=@s",
    ("@i",Guid.NewGuid().ToString("N")),("@s",p.ServerId.ToString("N")));
Check(!await registry.ReleaseAccountSqlAsync(p,b,ct,nextToken),"stale producer fenced");
Check(!await registry.IsCurrentAsync(p,ct),"stale epoch denies admission");
Check(await Scalar("SELECT COUNT(*) FROM gateway_startup_guard WHERE id=1 AND owner_id=@o",("@o",guardOwner.ToString("N")))==1,"persistent DB-wide guard retained");
Check(await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard WHERE owner_id=@o",("@o",guardOwner.ToString("N")))==1,"persistent channel guard retained");
Console.WriteLine($"PASS {passed} SQL checks. Test rows intentionally retained; never use this database for gameplay.");


// Real Redis and MySQL in the disposable runner. Exercise the same SQL guard,
// producer binding and account claim paths used by the Gateway diagnostic.
// No server listeners or gameplay are launched by this harness.
async Task RunRestartFixtureAsync()
{
    if (Environment.GetEnvironmentVariable("CORE_TEST_REDIS_HOST") != "127.0.0.1" ||
        Environment.GetEnvironmentVariable("CORE_TEST_REDIS_PORT") != "26379")
        throw new InvalidOperationException("Dedicated loopback Redis fixture required.");
    var queue = new JobQueue();
    try
    {
        using var redis = new RedisService(queue);
        Check(redis.Init(new[] { new RedisNode(1, "127.0.0.1", 26379) }, 2), "fixture Redis ready");
        string prefix = "cfg32:restart:" + Guid.NewGuid().ToString("N") + ":";
        var g11 = new TopologyScope(1, 1, 101);
        var g12 = new TopologyScope(1, 2, 102);
        var g21 = new TopologyScope(2, 1, 201);
        const ulong accountId = 4321;

        // Group account key must be shared by both channels, not by other groups.
        var lockA = new RedisDistributedLease(redis, prefix + g11.GroupAccountKey(accountId), 60000);
        var lockB = new RedisDistributedLease(redis, prefix + g12.GroupAccountKey(accountId), 60000);
        var lockC = new RedisDistributedLease(redis, prefix + g21.GroupAccountKey(accountId), 60000);
        Check(await lockA.AcquireAsync(ct) == RedisLeaseResult.Granted, "group1 Redis account acquired");
        Check(await lockB.AcquireAsync(ct) == RedisLeaseResult.Rejected, "group1 channel2 duplicate blocked in Redis");
        Check(await lockC.AcquireAsync(ct) == RedisLeaseResult.Granted, "group2 same account Redis independent");
        Check(await lockA.ReleaseAsync(ct) == RedisLeaseResult.Granted, "group1 account released");
        Check(await lockC.ReleaseAsync(ct) == RedisLeaseResult.Granted, "group2 account released");

        var routes = builder.Database == "cfg12_test_restart_g1" ? new[] { g11, g12 } : new[] { g21 };
        DurableRecoveryRegistry? retiredRegistry = null;
        ProducerIdentity? retiredProducer = null;
        RecoveryIdentity? retiredIdentity = null;
        string? retiredToken = null;
        foreach (var route in routes)
        {
            string name = $"g{route.GroupId}/c{route.ChannelId}/gw{route.GatewayId}";
            var initial = new ProducerIdentity(Guid.NewGuid(), 1, Guid.NewGuid());
            await Exec("INSERT INTO producer_identity(server_id,instance_epoch,instance_id) VALUES(@s,1,@i)",
                ("@s",initial.ServerId.ToString("N")),("@i",initial.InstanceId.ToString("N")));
            await Exec(@"INSERT INTO gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id)
                VALUES(@s,@g,@c,@w)",("@s",initial.ServerId.ToString("N")),("@g",route.GroupId),
                ("@c",route.ChannelId),("@w",route.GatewayId));
            var previous = initial;
            DurableRecoveryRegistry? oldRegistry = null;
            RecoveryIdentity? oldIdentity = null;
            string? oldToken = null;
            for (int cycle = 0; cycle < 2; cycle++)
            {
                Check(GatewayStartupGuard.TryClaim(cs, out var owner), name + " DB guard acquired");
                Check(GatewayChannelStartupGuard.TryClaim(cs, route, owner), name + " channel guard acquired");
                var current = new DurableRecoveryRegistry(cs,route,owner);
                var gatewayLease = new RedisDistributedLease(redis,prefix + route.GatewayLeaseKey,60000);
                Check(await gatewayLease.AcquireAsync(ct) == RedisLeaseResult.Granted, name + " Redis Gateway lease acquired");
                Check(await current.BindDiagnosticRunAsync(ct) == previous, name + " exact epoch bound");
                Check(await current.IsCurrentAsync(previous,ct), name + " current epoch admission");
                if (oldRegistry != null && oldIdentity != null && oldToken != null)
                {
                    Check(!await oldRegistry.IsCurrentAsync(initial,ct), name + " old epoch admission blocked");
                    Check(!await oldRegistry.ReleaseAccountSqlAsync(initial,oldIdentity,ct,oldToken), name + " old epoch release blocked");
                    Check(!await oldRegistry.UpdateAccountProofAsync(initial,oldIdentity,oldToken,true,ct), name + " old epoch proof blocked");
                    Check(!await oldRegistry.ClaimAccountWithEvidenceAsync(initial,oldIdentity,oldToken,ct), name + " old epoch claim blocked");
                }
                var accountLease = new RedisDistributedLease(redis,prefix + route.GroupAccountKey(accountId),60000);
                Check(await accountLease.AcquireAsync(ct) == RedisLeaseResult.Granted, name + " Redis account lease acquired");
                var claimOwner = Guid.NewGuid();
                var identity = new RecoveryIdentity(claimOwner,previous.ServerId,previous.InstanceEpoch,previous.InstanceId,
                    RecoveryKind.AccountRelease,accountId,claimOwner,(uint)route.GroupId,0,Guid.Empty,0,Guid.Empty);
                Check(await current.ClaimAccountWithEvidenceAsync(previous,identity,accountLease.OwnerToken,ct), name + " SQL account claim committed");
                if (retiredRegistry != null && retiredProducer != null && retiredIdentity != null && retiredToken != null)
                {
                    Check(!await retiredRegistry.ReleaseAccountSqlAsync(retiredProducer,retiredIdentity,ct,retiredToken),
                        name + " retired route or generation cannot release new account owner");
                    Check(await Scalar("SELECT COUNT(*) FROM world_account_session WHERE account_id=@a AND owner_id=@o",
                        ("@a",accountId),("@o",claimOwner.ToString("N")))==1, name + " new account owner preserved");
                }
                Check(await current.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct) == null,
                    name + " active account blocks epoch rotation");
                Check(await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard WHERE owner_id=@o",("@o",owner.ToString("N")))==1,
                    name + " rejection preserves guard");
                Check(await current.ReleaseAccountSqlAsync(previous,identity,ct,accountLease.OwnerToken), name + " SQL release committed");
                Check(await current.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct) == null,
                    name + " incomplete Redis proof blocks rotation");
                Check(await accountLease.ReleaseAsync(ct) == RedisLeaseResult.Granted, name + " Redis account token released");
                Check(await current.UpdateAccountProofAsync(previous,identity,accountLease.OwnerToken,true,ct), name + " verified release recorded");
                Check(await gatewayLease.ReleaseAsync(ct) == RedisLeaseResult.Granted, name + " Redis Gateway lease released");
                Check(await new DurableRecoveryRegistry(cs,route,Guid.NewGuid()).RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct) == null,
                    name + " wrong guard owner blocks rotation");
                Check(await current.RotateDiagnosticFixtureAsync(previous,previous.InstanceId,ct) == null,
                    name + " reused instance denied");
                await Exec("UPDATE gateway_recovery SET account_exposure=1 WHERE recovery_id=@id",
                    ("@id",identity.RecoveryId.ToString("N")));
                Check(await current.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct) == null,
                    name + " exposed history blocks rotation");
                await Exec("UPDATE gateway_recovery SET account_exposure=0 WHERE recovery_id=@id",
                    ("@id",identity.RecoveryId.ToString("N")));

                // The fixture owns every writer; release is deliberately not wired
                // to runtime or a managed DB administrative command.
                var rotations = await Task.WhenAll(
                    current.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct),
                    current.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct));
                Check(rotations.Count(x=>x!=null)==1, name + " exactly one rotation committed");
                var next = rotations.Single(x=>x!=null)!;
                Check(next.InstanceEpoch == previous.InstanceEpoch + 1 && next.InstanceId != previous.InstanceId,
                    name + " epoch advanced once");
                Check(await Scalar("SELECT COUNT(*) FROM gateway_startup_guard")==0 &&
                    await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard")==0, name + " paired guards released atomically");
                Check(!await current.IsCurrentAsync(previous,ct), name + " retired epoch fenced");
                Check(await Scalar("SELECT COUNT(*) FROM gateway_diagnostic_run WHERE server_id=@s AND instance_epoch=@e",
                    ("@s",previous.ServerId.ToString("N")),("@e",previous.InstanceEpoch))==1, name + " historical run retained");
                Check(await Scalar("SELECT COUNT(*) FROM gateway_recovery WHERE recovery_id=@id AND recovery_phase=2",
                    ("@id",identity.RecoveryId.ToString("N")))==1, name + " historical release proof retained");
                oldRegistry = current;
                oldIdentity = identity;
                oldToken = accountLease.OwnerToken;
                retiredRegistry = current;
                retiredProducer = previous;
                retiredIdentity = identity;
                retiredToken = accountLease.OwnerToken;
                previous = next;
            }
            Check(await Scalar("SELECT COUNT(*) FROM world_account_session")==0, name + " no remaining account ownership");
            Console.WriteLine("[CFG32 RESTART FIXTURE PASS] " + name + " two diagnostic cycles; no server processes started");
        }
    }
    finally { queue.Close(true); }
}
