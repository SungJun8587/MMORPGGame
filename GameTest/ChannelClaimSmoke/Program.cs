using Game.GatewayServer;
using Game.Persistence;
using Game.ZoneCommon;
using MySqlConnector;

// Explicitly isolated, pre-migrated DB. No automatic cleanup or production credentials.
var cs = Environment.GetEnvironmentVariable("CFG12_TEST_MYSQL");
if (string.IsNullOrWhiteSpace(cs))
    throw new InvalidOperationException("Set CFG12_TEST_MYSQL to a fresh cfg12_test_* database (001-044 applied).");
var builder = new MySqlConnectionStringBuilder(cs);
if (!builder.Database.StartsWith("cfg12_test_", StringComparison.Ordinal) || builder.Database.Length <= 11)
    throw new InvalidOperationException("Only a dedicated cfg12_test_* database is permitted.");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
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

var scope = new TopologyScope(1,1,101);
var registry = new DurableRecoveryRegistry(cs,scope);
Check(await registry.BindDiagnosticRunAsync(ct) == null,"missing mapping rejected");
var p = new ProducerIdentity(Guid.NewGuid(),1,Guid.NewGuid());
await Exec("INSERT INTO producer_identity(server_id,instance_epoch,instance_id) VALUES(@s,1,@i)",
    ("@s",p.ServerId.ToString("N")),("@i",p.InstanceId.ToString("N")));
await Exec("INSERT INTO gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id) VALUES(@s,1,1,101)",
    ("@s",p.ServerId.ToString("N")));
Check(await registry.BindDiagnosticRunAsync(ct) == p,"provisioned run bound");
Check(await registry.BindDiagnosticRunAsync(ct) == null,"same epoch cannot bind twice");
var other = new DurableRecoveryRegistry(cs,new TopologyScope(1,2,102));
Check(await other.BindDiagnosticRunAsync(ct) == null,"other channel cannot bind");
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
Check(await registry.ClaimAccountWithEvidenceAsync(p,a,token,ct),"claim and evidence committed");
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
Console.WriteLine($"PASS {passed} SQL checks. Test rows intentionally retained; never use this database for gameplay.");
