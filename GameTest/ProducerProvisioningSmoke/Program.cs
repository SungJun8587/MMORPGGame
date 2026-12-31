using Core.Data;
using MySqlConnector;

// Standalone fixture only. Never use a managed game DB or the application credentials.
if(args.Length!=1||args[0]!="--apply-fixture")throw new ArgumentException("Explicit --apply-fixture required.");
var cs=new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CORE_DATA_TEST_DB")??"");
if(cs.Server!="127.0.0.1"||cs.Port!=23306||cs.Database!="mmorpg_recovery_test_producer"||cs.UserID!="recovery_test")
    throw new InvalidOperationException("Expected dedicated producer fixture on 127.0.0.1:23306.");
cs.Pooling=false;cs.AllowUserVariables=true;
using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct=timeout.Token;
await using var db=new MySqlConnection(cs.ConnectionString);
await db.OpenAsync(ct);
async Task<object?> Scalar(string sql)
{
    await using var cmd=db.CreateCommand();cmd.CommandText=sql;return await cmd.ExecuteScalarAsync(ct);
}
async Task Exec(string sql)
{
    await using var cmd=db.CreateCommand();cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync(ct);
}
async Task<long> Count(string sql)=>Convert.ToInt64(await Scalar(sql));
void Check(bool ok,string name)
{
    if(!ok)throw new InvalidOperationException("FAIL: "+name);
    Console.WriteLine("PASS: "+name);
}
async Task Denied(Func<Task> call,string code,string name)
{
    try{await call();}catch(ProvisioningDiagnosticException e) when(e.Code==code){Check(true,name);return;}
    throw new InvalidOperationException("FAIL: "+name);
}
if(await Count("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE()")!=0)
    throw new InvalidOperationException("Fixture DB must start empty. No cleanup performed.");
string? schema=null;
for(string? root=AppContext.BaseDirectory;root!=null;root=Path.GetDirectoryName(root))
{
    string candidate=Path.Combine(root,"DatabaseMigrator","Schema","Game");
    if(Directory.Exists(candidate)){schema=candidate;break;}
}
if(schema==null)throw new DirectoryNotFoundException("DatabaseMigrator schema missing.");
foreach(string path in Directory.GetFiles(schema,"*.sql").OrderBy(p=>p,StringComparer.Ordinal))
    foreach(string sql in SqlScript.Split(File.ReadAllText(path)))await Exec(sql);
var routes=new[]{new ProducerRoute(1,1,101),new ProducerRoute(1,2,102)};
Task Run(bool apply)=>ProducerRegistration.RunAsync(db,routes,apply,ct);
await Denied(()=>Run(false),"PRODUCER-MISSING","read-only verification rejects missing producers");
Check(await Count("SELECT COUNT(*) FROM producer_identity")==0,"verify does not create producers");
string owner=Guid.NewGuid().ToString("N");
await Exec($"INSERT INTO gateway_startup_guard VALUES(1,'{owner}',UTC_TIMESTAMP(6))");
await Denied(()=>Run(true),"PRODUCER-INVENTORY","persistent guard blocks registration");
Check(await Count($"SELECT COUNT(*) FROM gateway_startup_guard WHERE owner_id='{owner}'")==1,"persistent guard is preserved");
await Exec($"DELETE FROM gateway_startup_guard WHERE id=1 AND owner_id='{owner}'"); // dedicated fixture ONLY
// Force the second route's mapping INSERT to fail; all earlier inserts must roll back.
await Exec("ALTER TABLE gateway_recovery_producer_scope ADD CONSTRAINT fixture_reject_channel2 CHECK (channel_id<>2)");
bool failed=false;
try{await Run(true);}catch(MySqlException e) when(e.Number==3819){failed=true;}
Check(failed,"second mapping fails deliberately");
Check(await Count("SELECT COUNT(*) FROM producer_identity")==0,"failed second mapping rolls back first identity");
Check(await Count("SELECT COUNT(*) FROM gateway_recovery_producer_scope")==0,"failed second mapping rolls back first mapping");
Check(await Count("SELECT COUNT(*) FROM gateway_startup_guard")==0,"failed second mapping rolls back temporary guard");
await Exec("ALTER TABLE gateway_recovery_producer_scope DROP CHECK fixture_reject_channel2");
await Run(true);
Check(await Count("SELECT COUNT(*) FROM producer_identity")==2,"two identities committed");
Check(await Count("SELECT COUNT(*) FROM gateway_recovery_producer_scope")==2,"two mappings committed");
Check(await Count("SELECT COUNT(*) FROM gateway_startup_guard")==0,"temporary guard not persisted");
const string identitySnapshot="SELECT GROUP_CONCAT(CONCAT(server_id,':',instance_epoch,':',instance_id) ORDER BY server_id SEPARATOR ',') FROM producer_identity";
string? before=Convert.ToString(await Scalar(identitySnapshot));
await Run(true);
Check(before==Convert.ToString(await Scalar(identitySnapshot)),"repeat registration preserves all identities");
await Run(false);
Check(before==Convert.ToString(await Scalar(identitySnapshot)),"read-only verification preserves all identities");
await Denied(()=>ProducerRegistration.RunAsync(db,new[]{new ProducerRoute(1,1,101),new ProducerRoute(1,2,999)},true,ct),
    "PRODUCER-MISMATCH","wrong topology mapping rejected");
Check(before==Convert.ToString(await Scalar(identitySnapshot)),"failed registration rolled back");
Check(await Count("SELECT COUNT(*) FROM gateway_startup_guard")==0,"rollback removes temporary guard");
// Fixture-only corruption to exercise fail-closed checks; never repair a real DB this way.
await Exec(@"INSERT INTO gateway_diagnostic_run(server_id,instance_epoch,instance_id,group_id,channel_id,gateway_id)
    SELECT s.server_id,p.instance_epoch,p.instance_id,s.group_id,s.channel_id,s.gateway_id
    FROM gateway_recovery_producer_scope s JOIN producer_identity p ON p.server_id=s.server_id WHERE s.channel_id=1");
await Denied(()=>Run(true),"PRODUCER-INVENTORY","consumed generation cannot be reissued");
await Denied(()=>Run(false),"PRODUCER-INVENTORY","consumed generation not ready for first start");
Check(before==Convert.ToString(await Scalar(identitySnapshot)),"consumed generation preserved");
await Exec("DELETE FROM gateway_diagnostic_run"); // isolated fixture only
await Exec("DELETE FROM gateway_recovery_producer_scope WHERE channel_id=2");
await Denied(()=>Run(true),"PRODUCER-PARTIAL","partial mapping cannot be guessed or repaired");
Check(before==Convert.ToString(await Scalar(identitySnapshot)),"orphan identity preserved");
Check(await Count("SELECT COUNT(*) FROM gateway_startup_guard")==0,"no persistent guard left by rejected registration");
Console.WriteLine("Producer fixture checks finished. Fixture retained for inspection; no automatic cleanup.");
