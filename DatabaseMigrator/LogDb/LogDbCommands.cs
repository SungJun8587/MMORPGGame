using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Game.LogServer;
using MySqlConnector;

internal static partial class LogDbCommands
{
    private static readonly HashSet<string> Modes=new(StringComparer.Ordinal)
    {
        "--local-logdb","--recover-logdb","--recover-quarantine","--create-logdb","--provision-logdb","--validate-logdb","--maintain-logdb",
        "--prepare-numeric-logdb","--extend-numeric-logdb","--check-numeric-logdb",
        "--plan-numeric-coverage","--ensure-numeric-coverage","--inspect-numeric-logdb",
        "--logdb-status","--logdb-status-all","--logdb-history","--logdb-backup","--logdb-restore","--logdb-backup-history","--logdb-verify-backup","--logdb-check-users","--logdb-create-user"
    };
    internal static bool Recognized(string[] args)=>args.Length>0&&Modes.Contains(args[0]);
    private static bool Write(string[] a)=>(a[0] is "--create-logdb" or "--provision-logdb" or "--prepare-numeric-logdb" or "--extend-numeric-logdb" or "--ensure-numeric-coverage")||
        (a[0]=="--maintain-logdb"&&a.Length>2&&(a[2] is "indexes" or "prepare" or "activate" or "extend"));
    private static bool PlanOnly(string[] a)=>a[0]=="--maintain-logdb"&&a.Length>2&&a[2]=="plan";
    private static bool Name(string? s)=>s!=null&&Regex.IsMatch(s,@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z",RegexOptions.CultureInvariant);
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if(args[0]=="--local-logdb")return await LogDbOperations.LocalAsync(args);
            if(args[0] is "--recover-logdb" or "--recover-quarantine")return await RecoverAsync(args);
            if(args[0].StartsWith("--logdb-",StringComparison.Ordinal))return await LogDbOperations.RunAsync(args);
            if(args.Length<4||args[^2]!="--server-root")throw new ArgumentException("Explicit GameServer source root required.");
            var a=args[..^2];string serverRoot=Path.GetFullPath(args[^1]),config=Path.GetFullPath(a[1]);
            if(!Directory.Exists(Path.Combine(serverRoot,"GatewayServer"))||!Directory.Exists(Path.Combine(serverRoot,"ZoneServer")))
                throw new InvalidDataException("Invalid GameServer source root.");
            var opt=CollectorOptions.Load(config);bool write=Write(a),plan=PlanOnly(a);
            if(write&&(a.Length<4||a[^2]!="--apply"||a[^1]!="--offline"))throw new ArgumentException("Writes require --apply --offline.");
            if((a[0]=="--create-logdb"&&a.Length!=4)||(a[0]=="--validate-logdb"&&a.Length!=2))throw new ArgumentException();
            var connection=ValidateTarget(opt,serverRoot,write,plan);
            using var offline=write?AcquireOffline(serverRoot,opt,config):null;
            using var stop=new CancellationTokenSource(a[0]=="--validate-logdb"?TimeSpan.FromSeconds(45):TimeSpan.FromMinutes(30));
            using var journal=write?LogDbOperations.StartJournal(serverRoot,opt,a[0],a[0]=="--maintain-logdb"?a[2]:null):null;
            if(a[0]=="--create-logdb")
            {
                // The topology-selected database name is validated before any DDL.
                var builder=new MySqlConnectionStringBuilder(connection!){Database="",Pooling=false,PersistSecurityInfo=false,AllowLoadLocalInfile=false};
                await using var db=new MySqlConnection(builder.ConnectionString);
                await db.OpenAsync(stop.Token);
                using var cmd=new MySqlCommand($"CREATE DATABASE IF NOT EXISTS `{opt.ExpectedDatabase}` CHARACTER SET utf8mb4",db);
                await cmd.ExecuteNonQueryAsync(stop.Token);
                journal?.Complete(true);
                Console.WriteLine("Dedicated LogDB created or already exists. Run --provision-logdb separately.");
                return 0;
            }
            if(a[0]=="--validate-logdb")
            {
                await using var db=await LogDbReadAccess.Open(opt,stop.Token);
                await new MySqlLogStore(opt,connection!).VerifyTablesAsync(stop.Token);
                if(opt.GroupId>0){using var check=new MySqlCommand("SELECT event_id FROM log_save_reason_evidence LIMIT 0",db);using var reader=await check.ExecuteReaderAsync(stop.Token);}
                Console.WriteLine("LogDB identity and required table queries verified (read-only).");
                return 0;
            }
            int result=await DispatchAsync(a);journal?.Complete(result==0);return result;
        }
        catch(Exception ex){Console.Error.WriteLine($"LogDB operation rejected/stopped: {ex.GetType().Name}. Verify topology, credentials, offline state and backup.");return 1;}
    }
    internal static string? ValidateTarget(CollectorOptions opt,string root,bool write,bool plan)
    {
        using var logs=LogDbOperations.LoadLogMapping(root);
        using var infra=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","Infrastructure.json")));
        using var topology=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","ServerTopology.json")));
        var l=logs.RootElement;
        LogDbOperations.ValidateUnifiedLogMapping(root,l);
        if(l.GetProperty("SchemaVersion").GetInt32()!=1||infra.RootElement.GetProperty("SchemaVersion").GetInt32()!=1||topology.RootElement.GetProperty("SchemaVersion").GetInt32()!=1)
            throw new InvalidDataException("Unsupported topology.");
        var groups=l.GetProperty("Groups");
        var groupIds=topology.RootElement.GetProperty("Groups").EnumerateArray().Select(x=>x.GetProperty("GroupId").GetInt32()).ToArray();
        if(groupIds.Any(x=>x<=0)||groupIds.Distinct().Count()!=groupIds.Length||
            !groups.EnumerateObject().Select(x=>x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(groupIds.Select(x=>x.ToString(CultureInfo.InvariantCulture))))
            throw new InvalidDataException("Group mapping mismatch.");
        var refs=new[]{l.GetProperty("GlobalLogDB").GetString()!}.Concat(groups.EnumerateObject().Select(x=>x.Value.GetString()!)).ToArray();
        if(refs.Distinct(StringComparer.Ordinal).Count()!=refs.Length)throw new InvalidDataException("Aliased log stores.");
        var gameRefs=new[]{topology.RootElement.GetProperty("Global").GetProperty("GlobalDB").GetString()}.Concat(topology.RootElement.GetProperty("Groups").EnumerateArray().Select(g=>g.GetProperty("GameDB").GetString()));
        if(gameRefs.Any(r=>refs.Contains(r,StringComparer.Ordinal)))throw new InvalidDataException("DB role collision.");
        var stores=infra.RootElement.GetProperty("MySql");var occupied=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var infraRefs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in stores.EnumerateObject().Where(x=>!refs.Contains(x.Name,StringComparer.Ordinal)))
        {infraRefs.Add(item.Name);occupied.Add(item.Value.GetProperty("Database").GetString()!);}
        foreach(string r in refs)
        {
            var n=stores.GetProperty(r).GetProperty("Database").GetString();
            if(infraRefs.Contains(r)||!Name(n)||!occupied.Add(n!))throw new InvalidDataException("DB role collision.");
        }
        string targetRef=opt.GroupId==0?refs[0]:groups.GetProperty(opt.GroupId.ToString(CultureInfo.InvariantCulture)).GetString()!;
        var target=stores.GetProperty(targetRef);
        string database=target.GetProperty("Database").GetString()!,host=target.GetProperty("Host").GetString()!,writer=target.GetProperty("User").GetString()!;
        uint port=target.GetProperty("Port").GetUInt32();
        if(!Name(database)||!Name(writer)||string.IsNullOrWhiteSpace(host)||port is <1 or >65535||opt.ExpectedDatabase!=database)
            throw new InvalidDataException("Collector DB identity mismatch.");
        string reader=target.TryGetProperty("ReaderUser",out var readerValue)?readerValue.GetString()!:writer+"_ro";
        if(!Name(reader))throw new InvalidDataException("Invalid reader account.");
        if(plan)return null;
        string env=$"MMORPG_LOGDB_{opt.ScopeFolder.ToUpperInvariant()}_{(write?"DBA":"READONLY")}_CONNECTION";
        string raw=Environment.GetEnvironmentVariable(env)??throw new InvalidDataException("Dedicated connection missing.");
        var cs=new MySqlConnectionStringBuilder(raw);
        if(cs.Database!=database||!string.Equals(cs.Server,host,StringComparison.OrdinalIgnoreCase)||cs.Port!=port||string.IsNullOrWhiteSpace(cs.UserID)||(!write && cs.UserID!=reader))
            throw new InvalidDataException("DB endpoint/account mismatch.");
        bool local=string.Equals(host,"localhost",StringComparison.OrdinalIgnoreCase)||(IPAddress.TryParse(host,out var address)&&IPAddress.IsLoopback(address));
        if(!local&&cs.SslMode!=MySqlSslMode.VerifyFull)throw new InvalidDataException("Remote database requires VerifyFull TLS.");
        return raw;
    }
    internal static FileStream AcquireOffline(string root,CollectorOptions opt,string config)
    => AcquireOfflineDirectory(root,opt,Path.GetDirectoryName(Path.GetFullPath(config))!);

    internal static FileStream AcquireOfflineDirectory(string root,CollectorOptions opt,string planDirectory)
    {
        string runtime=Path.Combine(root,"Runtime","TopologyStack");
        Directory.CreateDirectory(runtime);
        var handle=File.Open(Path.Combine(runtime,"supervisor.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try
        {
            if(File.Exists(Path.Combine(runtime,"active.json")))throw new InvalidOperationException("Game topology active.");
            if(File.Exists(Path.Combine(planDirectory,"RunState","Stack.lock"))||
                (opt.StopFile!=null&&File.Exists(Path.Combine(Path.GetDirectoryName(opt.StopFile)!,"Stack.lock"))))
                throw new InvalidOperationException("LogServer stack marker exists.");
            foreach(string name in new[]{"Game.AccountServer","Game.GatewayServer","Game.ZoneServer","Game.LogServer","LogServer"})
            {
                var processes=Process.GetProcessesByName(name);
                try{if(processes.Length!=0)throw new InvalidOperationException("Writer process present.");}
                finally{foreach(var p in processes)p.Dispose();}
            }
            // Remote, dotnet-hosted or independently launched writers must be stopped by the operator.
            return handle;
        }
        catch{handle.Dispose();throw;}
    }
}
