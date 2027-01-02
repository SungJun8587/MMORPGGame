using Game.SchemaCompatibility;
using Core.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Game.LogServer;
using MySqlConnector;

internal static partial class LogDbOperations
{
    internal sealed record Target(int Group,string Database,string Host,uint Port,string Writer,string PasswordEnv, string? ConfiguredReader=null)
    {
        internal string Reader=>ConfiguredReader??Writer+"_ro";
        internal string Scope=>Group==0?"Global":"Group"+Group.ToString("D2",CultureInfo.InvariantCulture);
        internal string Prefix=>"MMORPG_LOGDB_"+Scope.ToUpperInvariant();
        internal CollectorOptions Options=>new(){GroupId=Group,Scope=Group==0?"Global":"Group",ExpectedDatabase=Database,ConnectionStringEnvironment=Prefix+"_CONNECTION"};
    }
    private static bool Name(string? n)=>n!=null&&Regex.IsMatch(n,@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z",RegexOptions.CultureInvariant);
    internal static void ValidateUnifiedLogMapping(string root, JsonElement legacy)
    {
        using var topology=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","ServerTopology.json")));
        var t=topology.RootElement;
        var global=t.GetProperty("Global");
        var groups=t.GetProperty("Groups").EnumerateArray().ToArray();
        bool unified=global.TryGetProperty("LogDB",out var globalRef);
        if(!unified && !groups.Any(g=>g.TryGetProperty("LogDB",out _))) return;
        if(!unified || globalRef.GetString()!=legacy.GetProperty("GlobalLogDB").GetString())
            throw new InvalidDataException("Global LogDB mapping mismatch.");
        var mappings=legacy.GetProperty("Groups");
        if(mappings.EnumerateObject().Count()!=groups.Length || groups.Select(g=>g.GetProperty("GroupId").GetInt32()).Distinct().Count()!=groups.Length)
            throw new InvalidDataException("LogDB group mapping mismatch.");
        foreach(var g in groups)
            if(g.GetProperty("LogDB").GetString()!=mappings.GetProperty(g.GetProperty("GroupId").GetInt32().ToString(CultureInfo.InvariantCulture)).GetString())
                throw new InvalidDataException("LogDB group mapping mismatch.");
    }
    internal static JsonDocument LoadLogMapping(string root)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","ServerTopology.json")));
        var t=doc.RootElement;
        if(t.GetProperty("SchemaVersion").GetInt32()!=1) throw new InvalidDataException("Unsupported topology.");
        var groups=t.GetProperty("Groups").EnumerateArray().ToDictionary(g=>g.GetProperty("GroupId").GetInt32().ToString(CultureInfo.InvariantCulture),g=>g.GetProperty("LogDB").GetString());
        var mapping=JsonSerializer.Serialize(new { SchemaVersion=1, GlobalLogDB=t.GetProperty("Global").GetProperty("LogDB").GetString(), Groups=groups });
        var legacy=Path.Combine(root,"Config","LogServerTopology.json");
        if(File.Exists(legacy)) { using var old=JsonDocument.Parse(File.ReadAllText(legacy)); ValidateUnifiedLogMapping(root,old.RootElement); }
        return JsonDocument.Parse(mapping);
    }
    internal static Target[] Targets(string root)
    {
        using var doc=LoadLogMapping(root);
        using var infra=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","Infrastructure.json")));
        var l=doc.RootElement;
        ValidateUnifiedLogMapping(root, l);var refs=new List<(int Group,string Ref)>{(0,l.GetProperty("GlobalLogDB").GetString()!)};
        refs.AddRange(l.GetProperty("Groups").EnumerateObject().Select(p=>(int.Parse(p.Name,CultureInfo.InvariantCulture),p.Value.GetString()!)));
        var result=refs.Select(r=>{var d=infra.RootElement.GetProperty("MySql").GetProperty(r.Ref);return new Target(r.Group,d.GetProperty("Database").GetString()!,d.GetProperty("Host").GetString()!,d.GetProperty("Port").GetUInt32(),d.GetProperty("User").GetString()!,d.GetProperty("PasswordEnv").GetString()!,d.TryGetProperty("ReaderUser",out var reader)?reader.GetString():null);}).OrderBy(t=>t.Group).ToArray();
        if(result.Length>128||result.Any(t=>!Name(t.Database)||!Name(t.Writer)||!Name(t.PasswordEnv)||!Name(t.Reader)))throw new InvalidDataException("Invalid topology.");
        foreach(var t in result)LogDbCommands.ValidateTarget(t.Options,root,false,true);
        return result;
    }
    internal static MySqlConnectionStringBuilder Connection(Target t,string role)
    {
        string env=t.Prefix+(role=="writer"?"_CONNECTION":role=="reader"?"_READONLY_CONNECTION":"_DBA_CONNECTION");
        var c=new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable(env)??throw new InvalidDataException("Required connection missing."))
        {Pooling=false,PersistSecurityInfo=false,AllowLoadLocalInfile=false,ConnectionTimeout=8,DefaultCommandTimeout=30};
        if(c.Database!=t.Database||!string.Equals(c.Server,t.Host,StringComparison.OrdinalIgnoreCase)||c.Port!=t.Port||!Name(c.UserID)||
            string.IsNullOrEmpty(c.Password)||(role=="writer"&&c.UserID!=t.Writer)||(role=="reader"&&c.UserID!=t.Reader))throw new InvalidDataException("Connection target/account mismatch.");
        bool local=string.Equals(t.Host,"localhost",StringComparison.OrdinalIgnoreCase)||(IPAddress.TryParse(t.Host,out var ip)&&IPAddress.IsLoopback(ip));
        if(!local&&c.SslMode!=MySqlSslMode.VerifyFull)throw new InvalidDataException("Remote connection requires VerifyFull.");
        return c;
    }
    private static async Task<MySqlConnection> Open(Target t,string role,CancellationToken ct,bool requireScope=true)
    {
        var db=new MySqlConnection(Connection(t,role).ConnectionString);
        try
        {
            await db.OpenAsync(ct);
            if(role!="dba")await Exec(db,"SET SESSION TRANSACTION READ ONLY",ct);
            if(requireScope)await Scope(db,t,ct);
            return db;
        }
        catch{await db.DisposeAsync();throw;}
    }
    private static async Task Scope(MySqlConnection db,Target t,CancellationToken ct)
    {
        int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
        using var cmd=new MySqlCommand("SELECT DATABASE(),singleton,scope_kind,group_id,schema_version FROM log_scope",db);
        using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)||!MySqlSchemaCase.Matches(r.GetString(0),t.Database,caseMode)||r.GetInt32(1)!=1||r.GetString(2)!=t.Options.Scope||r.GetInt32(3)!=t.Group||r.GetInt32(4)!=1||await r.ReadAsync(ct))
            throw new InvalidDataException("LogDB scope mismatch.");
    }
    private static async Task Exec(MySqlConnection db,string sql,CancellationToken ct)
    {using var cmd=new MySqlCommand(sql,db);await cmd.ExecuteNonQueryAsync(ct);}
    private static async Task<long> Number(MySqlConnection db,string sql,CancellationToken ct)
    {using var cmd=new MySqlCommand(sql,db);return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);}
    private static async Task<HashSet<string>> Tables(MySqlConnection db,CancellationToken ct)
    {
        using var cmd=new MySqlCommand("SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE'",db);
        using var r=await cmd.ExecuteReaderAsync(ct);var set=new HashSet<string>(StringComparer.Ordinal);
        while(await r.ReadAsync(ct))set.Add(r.GetString(0));return set;
    }
    private static string[] Required(Target t)=>new[]{"log_scope","log_events","log_file_checkpoints"}.Concat(t.Group>0?new[]{"log_schema_features","log_save_reason_evidence"}.Concat(LogDbPartitionPlan.Tables.Select(x=>x.Table)):Array.Empty<string>()).ToArray();
    private static async Task<bool> Status(Target t,CancellationToken ct)
    {
        Console.WriteLine($"[{t.Scope}] {t.Host}:{t.Port}/{t.Database}");
        await using var db=await Open(t,"reader",ct);
        var tables=await Tables(db,ct);
        bool ok=true;
        foreach(string name in Required(t))
        {bool has=tables.Contains(name);Console.WriteLine($"  {name}: {(has?"PRESENT":"MISSING")}");ok&=has;}
        if(t.Group>0&&tables.Contains("log_schema_features"))
        {bool ready=await Number(db,"SELECT COUNT(*) FROM log_schema_features WHERE feature_name='economy' AND feature_version=2",ct)==1;Console.WriteLine("  economy marker: "+(ready?"READY":"MISMATCH"));ok&=ready;}
        var numeric=NumericLogProjection.Tables(t.Group).ToArray();
        bool any=numeric.Any(tables.Contains),all=numeric.All(tables.Contains);
        bool readyNumeric=false;
        if(any&&all)try{readyNumeric=await NumericLogProjection.IsReadyAsync(db,null,t.Group,ct);}catch(InvalidDataException){}
        Console.WriteLine("  numeric migration: "+(readyNumeric?"READY":any?"INCOMPLETE":"NOT APPLIED (legacy mode)"));
        if(any&&!readyNumeric)ok=false;
        if(t.Group>0&&readyNumeric)
        {
            var today=DateOnly.FromDateTime(DateTime.UtcNow);
            foreach(var table in LogDbPartitionPlan.Tables)
            {
                try
                {
                    var layout=await LogDbReadAccess.ReadLayout(db,table.Table+"_numeric",ct,"log_date");
                    var target=NumericPartitionPolicy.Target(table.Daily,today,14,3);
                    var extend=NumericPartitionPolicy.Plan(table,layout,target);
                    Console.WriteLine($"  {table.Table}_numeric: current end={layout[^2].LessThan:yyyy-MM-dd} target={target:yyyy-MM-dd} {(extend==null?"COVERED":"EXTEND REQUIRED")}");
                    ok&=extend==null;
                }
                catch(Exception ex) when(ex is not OperationCanceledException){Console.WriteLine($"  {table.Table}_numeric: layout/coverage unverified ({ex.GetType().Name})");ok=false;}
            }
        }
        Console.WriteLine($"  status: {(ok?"OBSERVED OK":"REVIEW REQUIRED")} (table/marker/coverage check, not full schema or row reconciliation)");
        return ok;
    }
    internal sealed record JournalEntry(Guid Id,DateTimeOffset Utc,int Group,string Database,string Operation,string Phase,string SchemaHash);
    private static string SchemaHash()
    {
        var assembly=typeof(LogDbOperations).Assembly;
        var hashes=new List<string>();
        foreach(string n in assembly.GetManifestResourceNames().Where(n=>n.Contains(".Schema.Log.",StringComparison.Ordinal)).OrderBy(x=>x,StringComparer.Ordinal))
        {using var stream=assembly.GetManifestResourceStream(n)!;hashes.Add(n+":"+Convert.ToHexString(SHA256.HashData(stream)));}
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",hashes))));
    }
    private static string JournalDir(string root)=>Path.Combine(root,"Runtime","LogDbMaintenance","History");
    internal sealed class Journal : IDisposable
    {
        private readonly string path;private readonly JournalEntry entry;private bool done;
        internal Journal(string root,CollectorOptions opt,string operation)
        {
            var id=Guid.NewGuid();entry=new(id,DateTimeOffset.UtcNow,opt.GroupId,opt.ExpectedDatabase!,operation,"STARTED",SchemaHash());
            Directory.CreateDirectory(JournalDir(root));path=Path.Combine(JournalDir(root),id.ToString("N")+".jsonl");Append(entry,FileMode.CreateNew);
        }
        private void Append(JournalEntry e,FileMode mode){using var f=new FileStream(path,mode,FileAccess.Write,FileShare.Read);byte[] bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e)+"\n");f.Write(bytes);f.Flush(true);}
        internal void Complete(bool success){if(done)return;Append(entry with {Utc=DateTimeOffset.UtcNow,Phase=success?"SUCCEEDED":"FAILED"},FileMode.Append);done=true;}
        public void Dispose(){if(!done)try{Complete(false);}catch{Console.Error.WriteLine("Journal terminal record could not be written; inspect STARTED entry.");}}
    }
    internal static Journal StartJournal(string root,CollectorOptions opt,string operation,string? sub=null)=>new(root,opt,operation+(sub==null?"":" "+sub));
    private static void History(string root,Target t)
    {
        string dir=JournalDir(root);if(!Directory.Exists(dir)){Console.WriteLine("No local operation history.");return;}
        foreach(var f in new DirectoryInfo(dir).EnumerateFiles("*.jsonl").OrderByDescending(x=>x.LastWriteTimeUtc).Take(1000))
        {
            if(f.Length>16384||f.LinkTarget!=null||(f.Attributes&FileAttributes.ReparsePoint)!=0)continue;
            try{foreach(var line in File.ReadLines(f.FullName)){var e=JsonSerializer.Deserialize<JournalEntry>(line);if(e!=null&&e.Group==t.Group&&e.Database==t.Database)Console.WriteLine($"{e.Utc:O} {e.Id:N} {e.Operation} {e.Phase} schema={e.SchemaHash}");}}
            catch{Console.WriteLine("Unreadable local history entry.");}
        }
        Console.WriteLine("Local operation history only; pre-existing schema and remote operations are not historical proof.");
    }
    internal static async Task<int> RunAsync(string[] args)
    {
        if(args.Length<3||args[^2]!="--server-root")throw new ArgumentException("Explicit GameServer root required.");
        string root=Path.GetFullPath(args[^1]);var a=args[..^2];var targets=Targets(root);
        using var time=new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var ct=time.Token;string cmd=a[0];bool write=cmd is "--logdb-backup" or "--logdb-restore" or "--logdb-create-user";
        if(cmd=="--logdb-status-all")
        {
            if(a.Length!=1)throw new ArgumentException();bool pass=true;
            foreach(var t in targets){using var per=CancellationTokenSource.CreateLinkedTokenSource(ct);per.CancelAfter(TimeSpan.FromSeconds(45));try{pass&=await Status(t,per.Token);}catch(Exception ex){Console.WriteLine($"[{t.Scope}] UNKNOWN {ex.GetType().Name}");pass=false;}}
            return pass?0:1;
        }
        if(a.Length<2||!int.TryParse(a[1],NumberStyles.None,CultureInfo.InvariantCulture,out int id))throw new ArgumentException("Group ID required (0=Global).");
        var target=targets.Single(t=>t.Group==id);
        int expected=cmd switch {"--logdb-status" or "--logdb-history" or "--logdb-check-users"=>2,"--logdb-backup-history" or "--logdb-verify-backup"=>3,"--logdb-backup" or "--logdb-restore"=>5,"--logdb-create-user"=>6,_=>0};
        if(a.Length!=expected||write&&(a[^2]!="--apply"||a[^1]!="--offline"))throw new ArgumentException("Invalid operation arguments.");
        if(cmd=="--logdb-status"){time.CancelAfter(TimeSpan.FromSeconds(45));return await Status(target,ct)?0:1;}
        if(cmd=="--logdb-history"){History(root,target);return 0;}
        if(cmd=="--logdb-backup-history"){LogDbBackup.History(target,a[2]);return 0;}
        if(cmd=="--logdb-verify-backup"){await LogDbBackup.Verify(target,a[2],ct);return 0;}
        if(cmd=="--logdb-check-users")return await CheckUsers(target,ct)?0:1;
        // Operator must stop remote/dotnet-hosted collectors too. Local supervisor guard is advisory.
        using var guard=LogDbCommands.AcquireOfflineDirectory(root,target.Options,Path.Combine(root,"Config"));
        string plans=Path.Combine(root,"LogServerPlans");
        if(Directory.Exists(plans))
            foreach(var plan in Directory.EnumerateDirectories(plans).Take(1001).Select((p,i)=>(p,i)))
            {if(plan.i>=1000||File.Exists(Path.Combine(plan.p,"RunState","Stack.lock")))throw new InvalidOperationException("LogServer plan marker or inspection limit.");}
        using var journal=StartJournal(root,target.Options,cmd);
        if(cmd=="--logdb-backup")await LogDbBackup.Create(target,a[2],ct);
        else if(cmd=="--logdb-restore")await LogDbBackup.Restore(target,a[2],ct);
        else await CreateUser(target,a[2],a[3],ct);
        journal.Complete(true);return 0;
    }
    private static async Task<bool> CheckUsers(Target t,CancellationToken ct)
    {
        bool ok=true;
        foreach(string role in new[]{"writer","reader"})
        {
            try
            {
                await using var db=await Open(t,role,ct);
                int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
                using var c=new MySqlCommand("SHOW GRANTS FOR CURRENT_USER",db);
                using var r=await c.ExecuteReaderAsync(ct);
                var grants=new List<string>();while(await r.ReadAsync(ct))grants.Add(r.GetString(0));
                bool pass=SharedGrantPolicy(grants,t.Database,role=="writer",caseMode);Console.WriteLine($"{t.Scope} {role}: {(pass?(t.Reader==t.Writer?"SHARED ACCOUNT GRANTS MATCH (not privilege-isolated)":"DIRECT GRANTS MATCH"):"REVIEW REQUIRED (missing, extra or unresolved grants)")}");ok&=pass;
            }
            catch(Exception e) when(e is not OperationCanceledException){Console.WriteLine($"{t.Scope} {role}: UNKNOWN ({e.GetType().Name}{(e is MySqlException sql?$" MySQL={sql.Number}":"")})");ok=false;}
        }
        return ok;
    }
    // Conservative: roles, wildcard DB matching, column grants, WITH GRANT OPTION and global grants require review.
    internal static bool GrantPolicy(IEnumerable<string> grants,string database,bool writer,int caseMode=0)
    {
        var expected=new HashSet<string>(writer?new[]{"SELECT","INSERT","UPDATE"}:new[]{"SELECT"},StringComparer.OrdinalIgnoreCase);
        var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string grant in grants)
        {
            if(grant.Contains("WITH GRANT OPTION",StringComparison.OrdinalIgnoreCase))return false;
            var m=Regex.Match(grant,@"\AGRANT (.+?) ON (.+?) TO .+\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
            if(!m.Success)return false;
            if(m.Groups[1].Value.Equals("USAGE",StringComparison.OrdinalIgnoreCase)&&m.Groups[2].Value=="*.*")continue;
            if(!MySqlSchemaCase.Matches(m.Groups[2].Value,"`"+database.Replace("_","\\_")+"`.*",caseMode))return false;
            // MySQL database wildcard '_' must be escaped in database grants. Unescaped underscores are ambiguous.
            if(database.Contains('_')&&m.Groups[2].Value=="`"+database+"`.*")return false;
            foreach(var p in m.Groups[1].Value.Split(',').Select(x=>x.Trim()))if(!expected.Contains(p))return false;else found.Add(p);
        }
        return found.SetEquals(expected);
    }
    private static bool SharedGrantPolicy(IEnumerable<string> grants,string database,bool writer,int caseMode)
    {
        var required=new HashSet<string>(writer?new[]{"SELECT","INSERT","UPDATE"}:new[]{"SELECT"},StringComparer.OrdinalIgnoreCase);
        foreach(var grant in grants)
        {
            var m=Regex.Match(grant,@"\AGRANT (.+?) ON (.+?) TO .+\z",RegexOptions.IgnoreCase);
            if(!m.Success)continue;
            if(m.Groups[2].Value!="*.*" && !MySqlSchemaCase.Matches(m.Groups[2].Value,"`"+database.Replace("_","\\_")+"`.*",caseMode))continue;
            foreach(var p in m.Groups[1].Value.Split(',').Select(x=>x.Trim()))
            {if(p.Equals("ALL PRIVILEGES",StringComparison.OrdinalIgnoreCase))return true;required.Remove(p);}
        }
        return required.Count==0;
    }
    private static async Task CreateUser(Target t,string role,string host,CancellationToken ct)
    {
        if(role is not ("writer" or "reader")||!Regex.IsMatch(host,@"\A[A-Za-z0-9][A-Za-z0-9.:-]{0,254}\z",RegexOptions.CultureInvariant))throw new ArgumentException("Exact account host required.");
        var user=Connection(t,role);var dba=Connection(t,"dba");
        if(string.IsNullOrEmpty(user.Password))throw new InvalidDataException("Dedicated account/password required.");
        if(user.UserID==dba.UserID) return;
        await using var db=await Open(t,"dba",ct);
        string account=$"'{user.UserID}'@'{host}'";
        using(var check=new MySqlCommand("SELECT COUNT(*) FROM mysql.user WHERE User=@u",db))
        {
            check.Parameters.AddWithValue("@u",user.UserID);
            if(Convert.ToInt64(await check.ExecuteScalarAsync(ct))==0)
            {using var c=new MySqlCommand("CREATE USER "+account+" IDENTIFIED BY @pw",db);c.Parameters.AddWithValue("@pw",user.Password);await c.ExecuteNonQueryAsync(ct);}
        }
        user.Database="";
        await using(var login=new MySqlConnection(user.ConnectionString))
        {
            await login.OpenAsync(ct);
            using var who=new MySqlCommand("SELECT CURRENT_USER()",login);
            if(!string.Equals(Convert.ToString(await who.ExecuteScalarAsync(ct)),user.UserID+"@"+host,StringComparison.Ordinal))throw new InvalidDataException("Existing account host mismatch.");
        }
        // Escape underscore in DB-level grants (MySQL wildcard semantics). No modification of existing accounts.
        string privileges=role=="writer"?"SELECT, INSERT, UPDATE":"SELECT";
        string grantDatabase=await MySqlSchemaCase.ModeAsync(db,ct)==1?t.Database.ToLowerInvariant():t.Database;
        await Exec(db,$"GRANT {privileges} ON `{grantDatabase.Replace("_","\\_")}`.* TO {account}",ct);
        Console.WriteLine("New dedicated user created. Verify login/grants with --logdb-check-users. A partial failure requires DBA review.");
    }
    internal static MySqlConnectionStringBuilder Dba(Target t)=>Connection(t,"dba");
    internal static Task<MySqlConnection> OpenDba(Target t,CancellationToken ct,bool requireScope)=>Open(t,"dba",ct,requireScope);
    internal static Task VerifyScope(MySqlConnection db,Target t,CancellationToken ct)=>Scope(db,t,ct);
}
