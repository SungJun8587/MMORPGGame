using Game.SchemaCompatibility;
using Core.Data;
using MySqlConnector;
using System.Text.RegularExpressions;

internal sealed class Provisioner(Plan plan,string userHost,bool existingUsers,CancellationToken ct)
{
    private const string State="cfg_db_provision_state";
    private const string Version="schema_version";
    private static string Role(Store s)=>s.Account?"account":"game";
    internal static bool ValidHost(string h)=>h=="%" || IsExactHost(h);
    private static bool IsExactHost(string h)
    {
        if(System.Net.IPAddress.TryParse(h,out var ip))
            return ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork&&ip.ToString()==h;
        // Exact DNS host, no wildcards or SQL metacharacters.
        return h.Length<=255 && Regex.IsMatch(h,@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z");
    }
    private async Task CheckNewUserHost(MySqlConnection admin,Store s)
    {
        if(existingUsers)return;
        string session=Convert.ToString(await Scalar(admin,"SELECT USER()"))??"";
        int separator=session.LastIndexOf('@');
        string observed=separator>=0?session[(separator+1)..]:"";
        if(!IsExactHost(observed))
            throw new ProvisioningDiagnosticException("DB-USER-HOST",s.Ref+": could not determine a supported exact client host. Inspect MySQL session manually.");
        Console.WriteLine("[HOST] "+s.Ref+": MySQL sees client host "+observed);
        // Explicit wildcard remains supported for legacy callers, but is not recommended.
        if(userHost!="%"&&!userHost.Equals(observed,StringComparison.OrdinalIgnoreCase)&&
            !(new[]{"localhost","127.0.0.1"}.Contains(userHost)&&new[]{"localhost","127.0.0.1"}.Contains(observed)))
            throw new ProvisioningDiagnosticException("DB-USER-HOST",s.Ref+": specify the observed exact client host with -UserHost before creating a new app user.");
    }
    private async Task<MySqlConnection> Open(Store s,bool admin,bool database=true)
    {
        var c=new MySqlConnection(s.Connection(admin,database).ConnectionString);
        try {await c.OpenAsync(ct);return c;}
        catch(MySqlException ex) when(ex.Number==1045)
        {
            await c.DisposeAsync();
            // Only extract a strictly allowed host token, never print server exception text.
            // MySQL 1045 typically reports the client's observed host.
            var match=Regex.Match(ex.Message,@"Access denied for user '[^'\r\n]*'@'([A-Za-z0-9.:-]{1,255})'",RegexOptions.CultureInvariant);
            if(match.Success)
                Console.Error.WriteLine($"[DB-LOGIN-HOST] {s.Ref} ({(admin?"admin":"application")}): server sees client host {match.Groups[1].Value}");
            throw;
        }
        catch{await c.DisposeAsync();throw;}
    }
    private async Task<object?> Scalar(MySqlConnection c,string sql,params (string,object)[] args)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.CommandTimeout=30;
        foreach(var (k,v) in args)cmd.Parameters.AddWithValue(k,v);
        return await cmd.ExecuteScalarAsync(ct);
    }
    private async Task<long> Count(MySqlConnection c,string sql,params (string,object)[] args)=>Convert.ToInt64(await Scalar(c,sql,args));
    private async Task<int> Exec(MySqlConnection c,string sql,MySqlTransaction? tx=null,params (string,object)[] args)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;cmd.Transaction=tx;cmd.CommandTimeout=300;
        foreach(var (k,v) in args)cmd.Parameters.AddWithValue(k,v);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
    private Task<long> Tables(MySqlConnection c,string db)=>Count(c,"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db",("@db",db));
    private Task<long> HasTable(MySqlConnection c,string db,string table)=>Count(c,"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db AND TABLE_NAME=@t AND TABLE_TYPE='BASE TABLE'",("@db",db),("@t",table));
    private static string UserSpec(Store s,string host)=>" '"+Plan.Id(s.User)+"'@'"+(ValidHost(host)?host:throw new InvalidDataException())+"' ";
    private async Task CheckQuiet(MySqlConnection c,Store s)
    {
        if(s.Account)return;
        foreach(string t in new[]{"gateway_startup_guard","gateway_channel_startup_guard","world_account_session","player_journal_receipt"})
            if(await HasTable(c,s.Database,t)>0 && await Count(c,"SELECT COUNT(*) FROM "+Plan.Q(t))!=0)
                throw new InvalidOperationException("Offline reconciliation required: "+t);
        if(await HasTable(c,s.Database,"player_ownership")>0&&await Count(c,"SELECT COUNT(*) FROM player_ownership WHERE phase<>0")!=0)throw new InvalidOperationException("Ownership not released");
        if(await HasTable(c,s.Database,"gateway_recovery")>0&&await Count(c,"SELECT COUNT(*) FROM gateway_recovery WHERE recovery_phase<>2")!=0)throw new InvalidOperationException("Unresolved recovery");
    }

    internal async Task InitializeAsync(bool resumeCompleted=false)
    {
        // Whole-plan preflight before any DDL. A resume skips only certified,
        // exact, accessible managed DBs. Never continue a pending migration.
        var completed=new List<Store>();
        var pending=new List<Store>();
        foreach(var s in plan.Stores)
        {
            _=s.Connection(false,true);
            await using var admin=await Open(s,true,false);
            if(await Tables(admin,s.Database)!=0)
            {
                if(!resumeCompleted)
                    throw new ProvisioningDiagnosticException("DB-NONEMPTY",s.Ref+": existing DB; inspect data and use ResumeCompleted only for verified managed DBs.");
                Console.WriteLine("[RESUME CHECK] "+s.Ref+": verify existing managed database.");
                await VerifyStore(s);
                await using var current=await Open(s,true);
                if(await ReadHistory(current,s)!=plan.For(s).Length)
                    throw new ProvisioningDiagnosticException("DB-UPDATE-REQUIRED",s.Ref+": cannot skip incomplete schema.");
                await CheckQuiet(current,s);
                completed.Add(s);
                continue;
            }
            long users=await Count(admin,"SELECT COUNT(*) FROM mysql.user WHERE User=@u",("@u",s.User));
            bool sharedAdmin=s.User==s.Connection(true,false).UserID;
            if(!sharedAdmin && users==0&&existingUsers)
                throw new ProvisioningDiagnosticException("DB-USER-POLICY",s.Ref+": application account policy mismatch; inspect existing empty target and users.");
            if(users!=0 || sharedAdmin)
            {
                await using var current=await Open(s,false,false); // verify existing credential before DDL
            }
            else await CheckNewUserHost(admin,s);
            pending.Add(s);
        }
        foreach(var s in completed)
            Console.WriteLine("[SKIP COMPLETE] "+s.Ref+": existing data and schema unchanged.");
        foreach(var s in pending)
        {
            Console.WriteLine("Initialize "+s.Ref+" / "+s.Database);
            await using(var admin=await Open(s,true,false))
            {
                // Recheck before creating user or DB to avoid touching nonempty targets.
                if(await Tables(admin,s.Database)!=0)
                    throw new ProvisioningDiagnosticException("DB-NONEMPTY",s.Ref+": changed during preflight.");
                bool sharedAdmin=s.User==s.Connection(true,false).UserID;
                await Exec(admin,"CREATE DATABASE IF NOT EXISTS "+Plan.Q(s.Database)+" DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci");
                if(!sharedAdmin && !existingUsers)
                {
                    long count=await Count(admin,"SELECT COUNT(*) FROM mysql.user WHERE User=@u",("@u",s.User));
                    if(count==0)
                        await Exec(admin,"CREATE USER"+UserSpec(s,userHost)+"IDENTIFIED BY @pw",null,("@pw",Plan.Env(s.PasswordEnv)));
                    await using var login=await Open(s,false,false);
                    string actual=Convert.ToString(await Scalar(login,"SELECT CURRENT_USER()"))??"";
                    if(actual!=s.User+"@"+userHost)throw new InvalidDataException("Existing account host mismatch.");
                    await Exec(admin,"GRANT SELECT,INSERT,UPDATE,DELETE ON "+Plan.Q(await MySqlSchemaCase.ModeAsync(admin,ct)==1?s.Database.ToLowerInvariant():s.Database)+".* TO"+UserSpec(s,userHost));
                }
            }
            // Fail before schema writes if app user cannot actually connect to the target.
            Console.WriteLine("[CHECK] "+s.Ref+": application login before migration");
            await using(var app=await Open(s,false))
            {
                await MySqlSchemaCase.SelectedAsync(app,s.Database,ct);
            }
            await using(var c=await Open(s,true)) {await Migrate(c,s,true);}
            await VerifyStore(s);
        }
    }

    private static readonly string[] LegacyAuthTables={"accounts","game_tickets","game_ticket_gate"};
    private async Task VerifyLegacyAuthAbsent(MySqlConnection c,Store s)
    {
        if(s.Account)return;
        if(await Count(c,"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db AND TABLE_NAME IN ('accounts','game_tickets','game_ticket_gate')",("@db",s.Database))!=0)
            throw new ProvisioningDiagnosticException("DB-CLEANUP-NOT-ABSENT",s.Ref+": legacy auth object still exists; inspect schema.");
    }
    private async Task CheckLegacyCleanup(MySqlConnection c,Store s)
    {
        if(s.Account)throw new InvalidOperationException("Cleanup must never target account DB.");
        foreach(string table in LegacyAuthTables)
        {
            if(await Count(c,"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db AND TABLE_NAME=@t AND TABLE_TYPE='BASE TABLE' AND ENGINE='InnoDB'",("@db",s.Database),("@t",table))!=1)
                throw new ProvisioningDiagnosticException("DB-CLEANUP-TABLE",s.Ref+": missing/unexpected legacy table "+table);
            long rows=await Count(c,"SELECT COUNT(*) FROM "+Plan.Q(table));
            if(table=="game_ticket_gate")
            {
                if(rows!=1||await Count(c,"SELECT COUNT(*) FROM game_ticket_gate WHERE id=1")!=1)
                    throw new ProvisioningDiagnosticException("DB-CLEANUP-DATA",s.Ref+": legacy ticket gate differs from the seed row.");
            }
            else if(rows!=0)
                throw new ProvisioningDiagnosticException("DB-CLEANUP-DATA",s.Ref+": "+table+" contains rows; preserve and migrate/review offline.");
        }
        const string names="('accounts','game_tickets','game_ticket_gate')";
        if(await Count(c,"SELECT COUNT(*) FROM information_schema.KEY_COLUMN_USAGE WHERE REFERENCED_TABLE_NAME IS NOT NULL AND ((TABLE_SCHEMA=@db AND TABLE_NAME IN "+names+") OR (REFERENCED_TABLE_SCHEMA=@db AND REFERENCED_TABLE_NAME IN "+names+"))",("@db",s.Database))!=0)
            throw new ProvisioningDiagnosticException("DB-CLEANUP-DEPENDENCY",s.Ref+": legacy table has foreign-key dependencies.");
        if(await Count(c,"SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_SCHEMA=@db AND EVENT_OBJECT_TABLE IN "+names,("@db",s.Database))!=0)
            throw new ProvisioningDiagnosticException("DB-CLEANUP-DEPENDENCY",s.Ref+": legacy table has triggers.");
        if(await Count(c,"SELECT COUNT(*) FROM information_schema.VIEW_TABLE_USAGE WHERE TABLE_SCHEMA=@db AND TABLE_NAME IN "+names,("@db",s.Database))!=0)
            throw new ProvisioningDiagnosticException("DB-CLEANUP-DEPENDENCY",s.Ref+": legacy table used by views.");
        // This project ships no routines/events. Fail conservatively on additional objects in the target.
        if(await Count(c,"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=@db",("@db",s.Database))!=0||
           await Count(c,"SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA=@db",("@db",s.Database))!=0)
            throw new ProvisioningDiagnosticException("DB-CLEANUP-DEPENDENCY",s.Ref+": contains routines/events; review dependencies manually.");
        Console.WriteLine("[CLEANUP CHECK] "+s.Ref+": empty legacy auth tables; gate seed only; no checked dependencies.");
    }

    internal async Task UpdateAsync(string backupRoot)
    {
        var pending=new List<Store>();
        // All stores must be reachable and clean before any change.
        foreach(var s in plan.Stores)
        {
            await using var c=await Open(s,true);
            int applied=await ReadHistory(c,s);await CheckQuiet(c,s);
            await VerifyStore(s,allowPrevious:true);
            if(applied==plan.For(s).Length)continue;
            if(s.Account||applied!=Plan.CleanupVersion-1)
                throw new ProvisioningDiagnosticException("DB-CLEANUP-PREVIOUS",s.Ref+": expected complete version 44 before cleanup.");
            await CheckLegacyCleanup(c,s);
            pending.Add(s);
        }
        // Complete every pending store backup before the first schema write.
        foreach(var s in pending)await BackupManager.Create(s,backupRoot,ct);
        foreach(var s in pending)
        {
            await using(var c=await Open(s,true)){await Migrate(c,s,false);}
            await VerifyStore(s);
        }
        if(pending.Count==0)Console.WriteLine("[SKIP COMPLETE] All stores already at target version.");
    }

    private async Task<int> ReadHistory(MySqlConnection c,Store s,bool allowBuilding=false)
    {
        if(await HasTable(c,s.Database,State)!=1||await HasTable(c,s.Database,Version)!=1)throw new ProvisioningDiagnosticException("DB-HISTORY-MISSING",s.Ref+": missing cfg_db_provision_state or schema_version; do not initialize over an existing nonempty database.");
        if(await Count(c,"SELECT COUNT(*) FROM "+State)!=1||
           await Count(c,"SELECT COUNT(*) FROM "+State+" WHERE id=1 AND db_role=@role AND pending_version IS NULL AND (ready=1 OR @building=1)",("@role",Role(s)),("@building",allowBuilding?1:0))!=1)
            throw new ProvisioningDiagnosticException("DB-HISTORY-NOT-READY",s.Ref+": marker pending, not ready, duplicate or role mismatch. Offline review required.");
        int target=Convert.ToInt32(await Scalar(c,"SELECT target_version FROM "+State+" WHERE id=1"));
        int index=0;var scripts=plan.For(s);
        await using var cmd=c.CreateCommand();cmd.CommandText="SELECT version,name,checksum FROM "+Version+" ORDER BY version";
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            if(index>=scripts.Length||reader.GetInt32(0)!=scripts[index].Version||
               reader.GetString(1)!=scripts[index].Name||reader.GetString(2)!=scripts[index].Hash)throw new ProvisioningDiagnosticException("DB-HISTORY-MISMATCH",s.Ref+$": unexpected migration record at row {index+1}; do not alter applied checksums.");
            index++;
        }
        if(!allowBuilding && (target<=0 || index!=target))throw new ProvisioningDiagnosticException("DB-HISTORY-TARGET",s.Ref+$": history rows={index}, declared target={target}.");
        return index;
    }
    private async Task Migrate(MySqlConnection c,Store s,bool fresh)
    {
        // Exact same advisory lock convention as Core.Data.MigrationRunner.
        string name="core_data_migration:"+await MySqlSchemaCase.SelectedAsync(c,s.Database,ct)+":schema_version";
        if(name.Length>64)name=name[..64];
        if(await Count(c,"SELECT GET_LOCK(@n,10)",("@n",name))!=1)throw new InvalidOperationException("Migration locked");
        try
        {
            if(fresh)
            {
                if(await Tables(c,s.Database)!=0)throw new InvalidOperationException("Database no longer empty");
                await Exec(c,"CREATE TABLE "+State+" (id TINYINT UNSIGNED PRIMARY KEY, db_role VARCHAR(8) NOT NULL, pending_version INT NULL, ready TINYINT UNSIGNED NOT NULL, target_version INT NOT NULL) ENGINE=InnoDB");
                await Exec(c,"INSERT INTO "+State+"(id,db_role,pending_version,ready,target_version) VALUES(1,@role,NULL,0,@target)",null,("@role",Role(s)),("@target",plan.For(s).Length));
                await Exec(c,"CREATE TABLE "+Version+" (version INT NOT NULL PRIMARY KEY,name VARCHAR(128) NOT NULL,checksum CHAR(64) NOT NULL,applied_at DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
            }
            int applied=await ReadHistory(c,s,fresh);
            await CheckQuiet(c,s);
            if(!fresh&&!s.Account&&applied==Plan.CleanupVersion-1)await CheckLegacyCleanup(c,s);
            await Exec(c,"UPDATE "+State+" SET ready=0,target_version=@target WHERE id=1",null,("@target",plan.For(s).Length));
            foreach(var migration in plan.For(s).Skip(applied))
            {
                Console.WriteLine($"  schema {migration.Version:D3} {migration.Name}");
                if(migration.Version==Plan.CleanupVersion)
                {
                    await CheckLegacyCleanup(c,s);
                }
                // DDL implicitly commits. Durable pending marker BEFORE any statement.
                // A failed or uncertain migration stays pending: NEVER auto-retry 011 or other DML.
                if(await Exec(c,"UPDATE "+State+" SET pending_version=@v WHERE id=1 AND pending_version IS NULL",null,("@v",migration.Version))!=1)
                    throw new InvalidOperationException("Could not mark pending");
                foreach(string statement in SqlScript.Split(migration.Text)) await Exec(c,statement);
                await using var tx=await c.BeginTransactionAsync(ct);
                if(await Exec(c,"INSERT INTO "+Version+"(version,name,checksum) VALUES(@v,@n,@h)",tx,("@v",migration.Version),("@n",migration.Name),("@h",migration.Hash))!=1||
                   await Exec(c,"UPDATE "+State+" SET pending_version=NULL WHERE id=1 AND pending_version=@v",tx,("@v",migration.Version))!=1)
                    throw new InvalidOperationException("Migration finish mismatch");
                await tx.CommitAsync(ct);
            }
            if(await ReadHistory(c,s,true)!=plan.For(s).Length)throw new InvalidOperationException("Incomplete history");
            if(!s.Account)await VerifyLegacyAuthAbsent(c,s);
            if(await Exec(c,"UPDATE "+State+" SET ready=1 WHERE id=1 AND ready=0 AND pending_version IS NULL")!=1)
                throw new InvalidOperationException("Could not certify ready");
        }
        finally
        {
            try{await Scalar(c,"SELECT RELEASE_LOCK(@n)",("@n",name));}catch{/* connection disposal releases lock */}
        }
    }

    internal async Task ReportAsync(bool history)
    {
        foreach(var s in plan.Stores)await ReportOne(s,history);
    }
    internal async Task ReportOne(Store s,bool history)
    {
        {
            await using var c=await Open(s,false);
            int applied=await ReadHistory(c,s);
            var scripts=plan.For(s);
            Console.WriteLine($"[STATUS] {s.Ref}: applied={applied}, target={scripts.Length}, pending={scripts.Length-applied}");
            if(history)
                foreach(var m in scripts.Take(applied))
                    Console.WriteLine($"[HISTORY] {s.Ref} {m.Version} {m.Name} {m.Hash}");
        }
    }
    internal Task ValidateOne(Store s)=>VerifyStore(s);
    internal async Task ValidateAsync()
    {
        foreach(var s in plan.Stores)await VerifyStore(s);
    }
    internal async Task VerifyLegacyForCopy(Store s,bool allowPrevious=false)
    {
        await using var c=await Open(s,true);
        int version=await ReadHistory(c,s);
        if(version!=plan.For(s).Length&&!(allowPrevious&&!s.Account&&version==Plan.CleanupVersion-1))throw new InvalidDataException("Legacy database must be at current managed version.");
        await CheckQuiet(c,s);
        if(!s.Account&&version==Plan.CleanupVersion)await VerifyLegacyAuthAbsent(c,s);
    }
    private async Task VerifyStore(Store s,bool allowPrevious=false)
    {
        Console.WriteLine("[CHECK] "+s.Ref+": login / TLS");
        await using var c=await Open(s,false);
        string? actual=Convert.ToString(await Scalar(c,"SELECT DATABASE()"));
        if(!MySqlSchemaCase.Matches(actual,s.Database,await MySqlSchemaCase.ModeAsync(c,ct)))throw new ProvisioningDiagnosticException("DB-TARGET",s.Ref+": selected database mismatch.");
        Console.WriteLine("[CHECK] "+s.Ref+": managed marker and migration history");
        int applied=await ReadHistory(c,s);
        if(applied!=plan.For(s).Length&&!(allowPrevious&&!s.Account&&applied==Plan.CleanupVersion-1))
            throw new ProvisioningDiagnosticException("DB-UPDATE-REQUIRED",s.Ref+": schema update pending.");
        if(!s.Account&&applied==Plan.CleanupVersion)await VerifyLegacyAuthAbsent(c,s);
        Console.WriteLine("[CHECK] "+s.Ref+": critical table/column reads");
        string[] checks=s.Account?new[]{"SELECT account_id,name,password_hash,created_at FROM accounts LIMIT 0"}:new[]{
            "SELECT char_id,account_id,hero_id FROM characters LIMIT 0","SELECT char_id FROM players LIMIT 0",
            "SELECT account_id FROM character_account_gate LIMIT 0","SELECT account_id,owner_id FROM world_account_session LIMIT 0",
            "SELECT char_id,ownership_epoch,save_revision FROM player_save_version LIMIT 0",
            "SELECT recovery_id,recovery_phase FROM gateway_recovery LIMIT 0",
            "SELECT server_id,instance_epoch,group_id,channel_id FROM gateway_diagnostic_run LIMIT 0"};
        foreach(string sql in checks){await using var cmd=c.CreateCommand();cmd.CommandText=sql;await using var rd=await cmd.ExecuteReaderAsync(ct);}
        Console.WriteLine("PASS "+s.Ref+": login / database / migration history / critical tables");
    }

    internal async Task ProvisionProducersAsync(ProducerTarget target,bool apply)
    {
        var s=target.Store;
        await VerifyStore(s);
        await using var c=await Open(s,apply); // verify with app, apply with admin
        await MySqlSchemaCase.SelectedAsync(c,s.Database,ct);
        string migrationLock="core_data_migration:"+await MySqlSchemaCase.SelectedAsync(c,s.Database,ct)+":schema_version";
        // Match existing migration lock; do not run registration concurrent with DDL.
        if(apply && await Count(c,"SELECT GET_LOCK(@n,10)",("@n",migrationLock))!=1)
            throw new ProvisioningDiagnosticException("PRODUCER-LOCK","Migration lock unavailable.");
        try
        {
            if(await ReadHistory(c,s)!=plan.For(s).Length)
                throw new ProvisioningDiagnosticException("DB-UPDATE-REQUIRED","Full managed game schema required.");
            await ProducerRegistration.RunAsync(c,target.Routes,apply,ct);
        }
        finally
        {
            // Connection pooling is disabled; closing also releases the advisory lock.
            if(apply)await c.CloseAsync();
        }
    }

    private void SameInstance(Store a,Store b)
    {if(a.Host!=b.Host||a.Port!=b.Port)throw new InvalidOperationException("Cross-server copy not supported");}
    internal async Task AuditAsync(string? source)
    {
        var a=plan.Stores.Single(x=>x.Account);
        await using var c=await Open(a,true);
        bool invalid=false;
        foreach(var g in plan.Stores.Where(x=>!x.Account))
        {
            SameInstance(a,g);string ga=Plan.Q(g.Database),ac=Plan.Q(a.Database);
            long chars=await Count(c,$"SELECT COUNT(*) FROM {ga}.characters");
            long orphans=await Count(c,$"SELECT COUNT(*) FROM {ga}.characters c LEFT JOIN {ac}.accounts a ON a.account_id=c.account_id WHERE a.account_id IS NULL");
            Console.WriteLine($"{g.Ref}: characters={chars}, account reference missing={orphans}");
            if(orphans>0)invalid=true;
        }
        if(source!=null)
        {
            string src=Plan.Q(source),dst=Plan.Q(a.Database);
            long rows=await Count(c,$"SELECT COUNT(*) FROM {src}.accounts");
            long collisions=await Count(c,$"SELECT COUNT(*) FROM {src}.accounts s JOIN {dst}.accounts d ON d.account_id=s.account_id OR d.name=s.name WHERE d.account_id<>s.account_id OR BINARY d.name<>BINARY s.name OR BINARY d.password_hash<>BINARY s.password_hash");
            Console.WriteLine($"Source account rows={rows}, identity conflicts={collisions}");
            if(collisions>0)invalid=true;
        }
        if(invalid)throw new InvalidOperationException("Account mapping incomplete or conflicting");
    }

    internal async Task CopyAccountsAsync(string source)
    {
        var target=plan.Stores.Single(x=>x.Account);
        if(source.Equals(target.Database,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Same source and target");
        if(new[]{"mysql","sys","information_schema","performance_schema"}.Contains(source,StringComparer.OrdinalIgnoreCase))throw new InvalidOperationException();
        await using var c=await Open(target,true);
        if(await ReadHistory(c,target)!=plan.Account.Length)throw new InvalidOperationException("Account schema incomplete");
        string src=Plan.Q(source),dst=Plan.Q(target.Database);
        // Only InnoDB source and destination on same authoritative MySQL host.
        foreach(string db in new[]{source,target.Database})
            if(await Count(c,"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db AND TABLE_NAME='accounts' AND ENGINE='InnoDB'",("@db",db))!=1)throw new InvalidOperationException("Account table not InnoDB");
        await using var tx=await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
        async Task<long> InTx(string sql)
        {
            await using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;cmd.CommandTimeout=300;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        if(await InTx($"SELECT COUNT(*) FROM {dst}.accounts")!=0)throw new InvalidOperationException("Destination account table not empty");
        long n=await InTx($"SELECT COUNT(*) FROM {src}.accounts");
        if(n==0)throw new InvalidOperationException("Source account table empty");
        await Exec(c,$"INSERT INTO {dst}.accounts(account_id,name,password_hash,created_at) SELECT account_id,name,password_hash,created_at FROM {src}.accounts",tx);
        if(await InTx($"SELECT COUNT(*) FROM {dst}.accounts")!=n||
           await InTx($"SELECT COUNT(*) FROM {src}.accounts s LEFT JOIN {dst}.accounts d ON d.account_id=s.account_id WHERE d.account_id IS NULL OR BINARY d.name<>BINARY s.name OR BINARY d.password_hash<>BINARY s.password_hash OR d.created_at<>s.created_at")!=0)
            throw new InvalidOperationException("Identity copy verification mismatch");
        await tx.CommitAsync(ct);
        Console.WriteLine($"Copied and verified {n} account rows; existing game databases unchanged.");
    }
}
