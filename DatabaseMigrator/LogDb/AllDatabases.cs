using Game.SchemaCompatibility;
using Core.Data;
using System.Globalization;
using System.Text.Json;
using Game.LogServer;
using MySqlConnector;

internal static partial class LogDbOperations
{
    private sealed record AllStore(Store Store, Target? Log, string Legacy);
    private static async Task<MySqlConnection> Admin(Store s,CancellationToken ct,bool select=false)
    {
        var db=new MySqlConnection(s.Connection(true,select).ConnectionString);
        try{await db.OpenAsync(ct);return db;}catch{await db.DisposeAsync();throw;}
    }
    private static async Task<bool> Exists(MySqlConnection db,string name,CancellationToken ct)
    {
        int mode=await MySqlSchemaCase.ModeAsync(db,ct);
        using var cmd=new MySqlCommand("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE BINARY LOWER(SCHEMA_NAME)=BINARY LOWER(@name)",db);
        cmd.Parameters.AddWithValue("@name",name);
        using var rows=await cmd.ExecuteReaderAsync(ct);
        if(!await rows.ReadAsync(ct))return false;
        string actual=rows.GetString(0);
        if(!MySqlSchemaCase.Matches(actual,name,mode)||await rows.ReadAsync(ct))
            throw new InvalidDataException("Ambiguous or mismatched schema: "+name);
        return true;
    }
    private static AllStore[] AllTargets(Plan plan,string root)
    {
        var logs=ActiveLocal(root);
        using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","ServerTopology.json")));
        var groups=doc.RootElement.GetProperty("Groups").EnumerateArray().ToDictionary(
            x=>x.GetProperty("GroupId").GetInt32(),x=>x.GetProperty("GameDB").GetString()!);
        if(groups.Count<1||groups.Count>64||groups.Keys.Any(x=>x<1)||!groups.Keys.ToHashSet().SetEquals(logs.Where(x=>x.Group!=0).Select(x=>x.Group)))
            throw new InvalidDataException("Game/log group mapping mismatch.");
        using var inf=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","Infrastructure.json")));
        using var logDoc=LogDbOperations.LoadLogMapping(root);
        var logRoot=logDoc.RootElement;
        ValidateUnifiedLogMapping(root, logRoot);
        if(inf.RootElement.GetProperty("MySql").EnumerateObject().Count()!=plan.Stores.Length+logs.Length||
            logRoot.GetProperty("GlobalLogDB").GetString()!=ManagedDatabaseNames.GlobalLog||
            groups.Keys.Any(id=>logRoot.GetProperty("Groups").GetProperty(id.ToString(CultureInfo.InvariantCulture)).GetString()!=ManagedDatabaseNames.Log(id)))
            throw new InvalidDataException("Unmapped database or noncanonical log reference.");
        var all=new List<AllStore>();
        var g=plan.Stores.Single(x=>x.Account);
        if(g.Ref!=ManagedDatabaseNames.Global||g.Database!=ManagedDatabaseNames.Global)throw new InvalidDataException("Expected GlobalDB.");
        all.Add(new(g,null,"account"));
        foreach(var pair in groups.OrderBy(p=>p.Key))
        {
            var s=plan.Stores.Single(x=>x.Ref==pair.Value&&!x.Account);
            if(s.Ref!=ManagedDatabaseNames.Game(pair.Key)||s.Database!=s.Ref)throw new InvalidDataException("Managed GameDB mismatch.");
            all.Add(new(s,null,"game"+pair.Key.ToString("D2",CultureInfo.InvariantCulture)));
        }
        foreach(var t in logs)
        {
            string name=t.Group==0?ManagedDatabaseNames.GlobalLog:ManagedDatabaseNames.Log(t.Group);
            if(t.Database!=name||t.Host!="127.0.0.1"||t.Port is <1 or >65535)
                throw new InvalidDataException("Managed LogDB mismatch.");
            all.Add(new(new Store(name,false,t.Host,t.Port,t.Database,t.Writer,t.PasswordEnv),t,
                t.Group==0?"log_global":"log_group"+t.Group.ToString("D2",CultureInfo.InvariantCulture)));
        }
        var users=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var a in all)
        {
            if(!names.Add(a.Store.Database))
                throw new InvalidDataException("Duplicate database.");
        }
        return all.ToArray();
    }
    // All commands use the same canonical inventory and the existing offline supervisor fence.
    internal static async Task<int> AllAsync(string[] args)
    {
        string stage="arguments";
        try
        {
            if(args.Length<2)throw new ArgumentException();
            string mode=args[1];
            if(mode is not ("plan" or "create" or "update" or "validate" or "status" or "backup" or "drop" or "reset" or "legacy" or "history"))throw new ArgumentException();
            string? root=null,migrations=null,backup=null;
            string host="localhost";bool apply=false,offline=false,existing=false;
            var seen=new HashSet<string>();
            for(int i=2;i<args.Length;i++)
            {
                if(!seen.Add(args[i]))throw new ArgumentException();
                switch(args[i])
                {
                    case "--server-root":root=Path.GetFullPath(args[++i]);break;
                    case "--migration-root":migrations=Path.GetFullPath(args[++i]);break;
                    case "--backup-root":backup=Path.GetFullPath(args[++i]);break;
                    case "--user-host":host=args[++i];break;
                    case "--apply":apply=true;break;
                    case "--offline":offline=true;break;
                    case "--existing-users":existing=true;break;
                    default:throw new ArgumentException();
                }
            }
            if(root==null||migrations==null||!Directory.Exists(Path.Combine(root,"GatewayServer"))||
                !Directory.Exists(Path.Combine(root,"ZoneServer"))||!Provisioner.ValidHost(host)||host=="%")throw new ArgumentException();
            bool write=mode is "create" or "update" or "backup" or "drop" or "reset" or "legacy";
            if((apply||offline)&&(!write||!apply||!offline))throw new ArgumentException("Writes require both flags.");
            if(existing&&mode!="create")throw new ArgumentException("ExistingUsers applies only to create.");
            stage="inventory";
            var config=Path.Combine(root,"Config");
            var plan=new Plan(config,migrations);
            plan.RequireCleanupScope(config);
            var all=AllTargets(plan,root);
            foreach(var a in all)Console.WriteLine($"[TARGET] {a.Store.Host}:{a.Store.Port}/{a.Store.Database} role={(a.Log==null?(a.Store.Account?"global":"game"):"log")}");
            if(mode=="legacy")foreach(var a in all)Console.WriteLine($"[COPY PLAN] {a.Legacy} -> {a.Store.Database}");
            if(mode=="plan"||write&&!apply){Console.WriteLine("[PLAN ONLY] No MySQL access or changes. For writes pass --apply --offline.");return 0;}
            using var timeout=new CancellationTokenSource(TimeSpan.FromHours(2));
            var ct=timeout.Token;
            var tool=new Provisioner(plan,host,existing,ct);
            var logTargets=all.Where(x=>x.Log!=null).Select(x=>x.Log!).ToArray();
            if(!write)
            {
                stage=mode;
                bool ok=true;
                // Every store is visited, even if another store is missing.
                foreach(var a in all)
                {
                    try
                    {
                        if(a.Log!=null)
                        {
                            if(mode=="history")History(root,a.Log);
                            else if(mode=="validate")await VerifyLocal(a.Log,ct);
                            else ok &= await Status(a.Log,ct);
                        }
                        else if(mode=="validate"){await tool.ValidateOne(a.Store);if(!a.Store.Account)await VerifyExtensions(a.Store,ct);}
                        else await tool.ReportOne(a.Store,mode=="history");
                    }
                    catch(Exception ex) when(ex is not OperationCanceledException)
                    {Console.Error.WriteLine($"[FAIL] {a.Store.Ref}: {ex.GetType().Name}"+(ex is MySqlException sql?$" MySQL={sql.Number}":""));ok=false;}
                }
                return ok?0:1;
            }
            using var guard=LogDbCommands.AcquireOfflineDirectory(root,logTargets[0].Options,config);
            string plans=Path.Combine(root,"LogServerPlans");
            if(Directory.Exists(plans)&&Directory.EnumerateDirectories(plans).Any(p=>File.Exists(Path.Combine(p,"RunState","Stack.lock"))))
                throw new InvalidOperationException("LogServer plan marker present.");
            backup??=Path.Combine(migrations,"Backups");
            // Strict matching with existing runtime/manifest name checks (Linux MySQL Docker default).
            var present=new List<AllStore>();
            stage="preflight";
            foreach(var a in all)
            {
                await using var db=await Admin(a.Store,ct);
                int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
                Console.WriteLine($"[MYSQL CASE] {a.Store.Ref}: {caseMode}");
                if(await Exists(db,a.Store.Database,ct))present.Add(a);
                if(a.Log!=null)
                {
                    var l=Dba(a.Log);var d=a.Store.Connection(true,false);
                    if(l.UserID!=d.UserID||l.Password!=d.Password)throw new InvalidDataException("Use the same administrative account for all stores.");
                }
            }
            if(mode=="legacy")
            {
                await CopyLegacy(all,present,tool,root,host,backup,ct);
                return 0;
            }
            // Avoid silently abandoning a legacy store during normal create/reset.
            if(mode=="create")
                foreach(var a in all.Except(present))
                {
                    await using var db=await Admin(a.Store,ct);
                    if(await Exists(db,a.Legacy,ct))throw new InvalidDataException("Legacy source exists: "+a.Legacy+"; use legacy migration.");
                }
            if(mode is "drop" or "reset" or "backup" or "update")
            {
                stage="verify before backup";
                if((mode is "reset" or "update") && present.Count!=all.Length)
                    throw new InvalidDataException("Reset/update requires every configured schema; create or repair missing schemas first.");
                foreach(var a in present)
                {
                    if(a.Log==null)await tool.VerifyLegacyForCopy(a.Store,mode=="update");
                    else {await using var db=await OpenDba(a.Log,ct,true);}
                }
                if(mode is "drop" or "reset")
                {
                    // Before reset, prove credentials and grants still work; drop alone
                    // also refuses unknown/incomplete schema identities.
                    if(mode=="reset")
                    {
                        await tool.ValidateAsync();
                        foreach(var l in logTargets)await VerifyLocal(l,ct);
                    }
                    if(Console.IsInputRedirected)throw new InvalidOperationException("Interactive terminal required.");
                    foreach(var a in present)Console.WriteLine($"[DELETE] {a.Store.Host}:{a.Store.Port}/{a.Store.Database}");
                    Console.WriteLine("All listed data will be removed after verified backups. Type DROP ALL DATABASES to continue:");
                    if(Console.ReadLine()!="DROP ALL DATABASES"){Console.WriteLine("Cancelled; no changes.");return 2;}
                }
                stage="backup";
                foreach(var a in present)
                {
                    // Preserve the existing per-role backup/restore formats and verify each dump.
                    if(a.Log==null)await BackupManager.Create(a.Store,backup,ct);
                    else await LogDbBackup.Create(a.Log,backup,ct);
                }
                if(mode=="backup")return present.Count==all.Length?0:1;
                if(mode is "drop" or "reset")
                {
                    stage="drop (DDL is not transactional)";
                    // Recheck existence before each DROP; no arbitrary names, aliases, or system DBs.
                    foreach(var a in present)
                    {
                        await using var db=await Admin(a.Store,ct);
                        if(!await Exists(db,a.Store.Database,ct))throw new InvalidOperationException("Target changed after backup.");
                        await Exec(db,"DROP DATABASE "+Plan.Q(a.Store.Database),ct);
                        Console.WriteLine("[DROPPED] "+a.Store.Database);
                    }
                    if(mode=="drop")return 0;
                    tool=new Provisioner(plan,host,true,ct);
                }
            }
            stage="economy extension preflight";
            foreach(var a in present.Where(x=>x.Log==null&&!x.Store.Account))
            {
                if(mode=="reset")continue;
                if(!await InspectExtensions(a.Store,ct) && mode=="create")
                    await BackupManager.Create(a.Store,backup,ct);
            }
            stage="log preflight";
            var work=new List<LocalPlan>();
            foreach(var l in logTargets)work.Add(await InspectLocal(l,host,mode=="update",ct));
            stage="game/global "+mode;
            if(mode=="update")await tool.UpdateAsync(backup);
            else await tool.InitializeAsync(true);
            stage="game economy extensions";
            foreach(var a in all.Where(x=>x.Log==null&&!x.Store.Account))
                await EnsureExtensions(a.Store,root,ct);
            stage="log "+mode;
            foreach(var item in work)await ApplyLocal(item,root,mode,ct);
            Console.WriteLine("[OK] All configured schemas processed.");
            return 0;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] {stage}: {ex.GetType().Name}"+(ex is MySqlException sql?$" MySQL={sql.Number}":""));
            if(ex is ProvisioningDiagnosticException || ex is InvalidDataException || ex is ArgumentException)
                Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Inspect partial DDL and backups before retrying. No automatic deletion or recovery.");
            return 1;
        }
    }
    private static readonly string[] EconomyAuditTables=["economy_audit_scope","economy_save_ledger","economy_event_outbox"];
    private static readonly string[] EconomyIdentityTables=["economy_identity_scope","economy_save_identity","economy_equipment_registry","economy_equipment_unit"];
    private static int GameGroup(Store s)=>int.Parse(s.Ref["GameDB".Length..],CultureInfo.InvariantCulture);
    private static async Task<bool> InspectExtensions(Store s,CancellationToken ct)
    {
        await using var db=await Admin(s,ct,true);
        var tables=await Tables(db,ct);
        bool complete=true;
        foreach(var family in new[]{EconomyAuditTables,EconomyIdentityTables})
        {
            int count=family.Count(tables.Contains);
            if(count==0){complete=false;continue;}
            if(count!=family.Length)throw new InvalidDataException("Partial economy extension: "+s.Ref);
            string scope=Plan.Q(family[0]);
            if(await Number(db,"SELECT COUNT(*) FROM "+scope,ct)!=1||
                await Number(db,"SELECT COUNT(*) FROM "+scope+" WHERE singleton=1 AND group_id="+GameGroup(s).ToString(CultureInfo.InvariantCulture)+" AND feature_version=1",ct)!=1)
                throw new InvalidDataException("Missing or wrong economy scope: "+s.Ref);
        }
        if(tables.Contains(EconomyIdentityTables[0])&&!tables.Contains(EconomyAuditTables[0]))
            throw new InvalidDataException("Missing economy audit dependency.");
        return complete;
    }
    private static async Task VerifyExtensions(Store s,CancellationToken ct)
    {
        // Validation is read-only; existing application account is sufficient.
        await using var db=new MySqlConnection(s.Connection(false,true).ConnectionString);
        await db.OpenAsync(ct);
        var tables=await Tables(db,ct);
        foreach(var family in new[]{EconomyAuditTables,EconomyIdentityTables})
        {
            if(!family.All(tables.Contains))throw new InvalidDataException("Economy extension missing: "+s.Ref);
            var name=Plan.Q(family[0]);
            if(await Number(db,"SELECT COUNT(*) FROM "+name,ct)!=1||
                await Number(db,"SELECT COUNT(*) FROM "+name+" WHERE singleton=1 AND group_id="+GameGroup(s).ToString(CultureInfo.InvariantCulture)+" AND feature_version=1",ct)!=1)
                throw new InvalidDataException("Economy scope mismatch: "+s.Ref);
        }
    }
    private static async Task EnsureExtensions(Store s,string root,CancellationToken ct)
    {
        if(await InspectExtensions(s,ct))return;
        await using var db=await Admin(s,ct,true);
        var tables=await Tables(db,ct);
        foreach(var (family,file) in new[]{(EconomyAuditTables,"EL12_EconomyOutbox.sql"),(EconomyIdentityTables,"EL14_EconomyIdentity.sql")})
        {
            if(family.All(tables.Contains))continue;
            foreach(var sql in SqlScript.Split(File.ReadAllText(Path.Combine(root,"Persistence","Operations",file))))
                await Exec(db,sql,ct);
            await Exec(db,"INSERT INTO "+Plan.Q(family[0])+"(singleton,group_id,feature_version) VALUES(1,"+GameGroup(s).ToString(CultureInfo.InvariantCulture)+",1)",ct);
        }
        await VerifyExtensions(s,ct);
    }
    private static async Task<Dictionary<string,long>> RowCounts(Store s,CancellationToken ct)
    {
        await using var db=await Admin(s,ct,true);
        // The supplied managed schemas contain only InnoDB base tables; no cross-schema
        // FKs or stored SQL. Refuse custom objects rather than silently copying incompletely.
        if(await Number(db,"SELECT (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND (TABLE_TYPE<>'BASE TABLE' OR ENGINE<>'InnoDB'))+(SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.KEY_COLUMN_USAGE WHERE REFERENCED_TABLE_SCHEMA IS NOT NULL AND ((TABLE_SCHEMA=DATABASE() AND REFERENCED_TABLE_SCHEMA<>DATABASE()) OR (REFERENCED_TABLE_SCHEMA=DATABASE() AND TABLE_SCHEMA<>DATABASE())))",ct)!=0)
            throw new InvalidDataException("Unsupported legacy database objects.");
        var tables=await Tables(db,ct);
        var result=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach(var t in tables)result.Add(t,await Number(db,"SELECT COUNT(*) FROM "+Plan.Q(t),ct));
        return result;
    }
    private static async Task CopyLegacy(AllStore[] all,List<AllStore> present,Provisioner tool,string root,string host,string backup,CancellationToken ct)
    {
        var work=new List<(AllStore Target,Store Source,Dictionary<string,long> Rows,string Dump)>();
        // No target is modified unless every selected source is backed up and target is absent.
        foreach(var a in all)
        {
            await using var db=await Admin(a.Store,ct);
            if(!await Exists(db,a.Legacy,ct)){Console.WriteLine("[SKIP NO LEGACY] "+a.Legacy);continue;}
            if(present.Contains(a))throw new InvalidDataException("Target already exists: "+a.Store.Database+". No merge or overwrite.");
            var source=a.Store with {Database=a.Legacy};
            if(a.Log==null)await tool.VerifyLegacyForCopy(source);
            else
            {
                await using var check=await Admin(source,ct,true);
                // Validate source scope without changing its credentials or configuration.
                await Scope(check,a.Log with {Database=a.Legacy},ct);
            }
            var rows=await RowCounts(source,ct);
            if(rows.Count==0)throw new InvalidDataException("Legacy schema empty.");
            if(a.Log==null)
            {
                _=a.Store.Connection(false,true);
                using var u=new MySqlCommand("SELECT COUNT(*) FROM mysql.user WHERE User=@u",db);
                u.Parameters.AddWithValue("@u",a.Store.User);
                if(Convert.ToInt64(await u.ExecuteScalarAsync(ct))!=0)throw new InvalidDataException("New game/global user already exists; DBA review required.");
                var actual=Convert.ToString(await new MySqlCommand("SELECT SUBSTRING_INDEX(USER(),'@',-1)",db).ExecuteScalarAsync(ct));
                if(!string.Equals(actual,host,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Specify exact observed MySQL client host: "+actual);
            }
            else _=await InspectLocal(a.Log,host,false,ct);
            string dump=await BackupManager.Create(source,backup,ct);
            work.Add((a,source,rows,dump));
        }
        foreach(var w in work)
        {
            var a=w.Target;
            await using var db=await Admin(a.Store,ct);
            if(await Exists(db,a.Store.Database,ct))throw new InvalidDataException("Target appeared during migration.");
            // Preserve source default charset/collation via information_schema. Identifiers are validated.
            using var schema=new MySqlCommand("SELECT DEFAULT_CHARACTER_SET_NAME,DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@db",db);
            schema.Parameters.AddWithValue("@db",w.Source.Database);
            string charset,collation;
            using(var r=await schema.ExecuteReaderAsync(ct))
            {if(!await r.ReadAsync(ct))throw new InvalidDataException("Legacy schema disappeared.");charset=Plan.Id(r.GetString(0));collation=Plan.Id(r.GetString(1));}
            await Exec(db,"CREATE DATABASE "+Plan.Q(a.Store.Database)+" CHARACTER SET "+charset+" COLLATE "+collation,ct);
            await BackupManager.Restore(a.Store,w.Dump,ct,w.Source);
            var copied=await RowCounts(a.Store,ct);
            if(copied.Count!=w.Rows.Count||w.Rows.Any(p=>!copied.TryGetValue(p.Key,out long value)||value!=p.Value))
                throw new InvalidDataException("Copied row counts differ. Sources retained.");
            if(a.Log==null)
            {
                string spec="'"+Plan.Id(a.Store.User)+"'@'"+host+"'";
                using var u=new MySqlCommand("CREATE USER "+spec+" IDENTIFIED BY @pw",db);
                u.Parameters.AddWithValue("@pw",Plan.Env(a.Store.PasswordEnv));
                await u.ExecuteNonQueryAsync(ct);
                await Exec(db,"GRANT SELECT,INSERT,UPDATE,DELETE ON "+Plan.Q(await MySqlSchemaCase.ModeAsync(db,ct)==1?a.Store.Database.ToLowerInvariant():a.Store.Database)+".* TO "+spec,ct);
                await tool.ValidateOne(a.Store);
                if(!a.Store.Account)await EnsureExtensions(a.Store,root,ct);
            }
            else
            {
                var local=await InspectLocal(a.Log,host,false,ct);
                await ApplyLocal(local,root,"legacy",ct);
            }
            Console.WriteLine($"[COPIED] {w.Source.Database} -> {a.Store.Database}; row counts verified; source retained.");
        }
        Console.WriteLine("[LEGACY] No source deleted. Create missing worlds separately; validate and audit account mappings before restart.");
    }
}
