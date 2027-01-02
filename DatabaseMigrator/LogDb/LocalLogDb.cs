using Game.SchemaCompatibility;
using Core.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Game.LogServer;
using MySqlConnector;

internal static partial class LogDbOperations
{
    private sealed record LocalPlan(Target Db, string Host, bool Create, bool Numeric, string[] NewRoles);
    private static readonly string[] LocalRoles = ["writer", "reader"];

    private static Target[] ActiveLocal(string root)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"Config","ServerTopology.json")));
        var active = doc.RootElement.GetProperty("Groups").EnumerateArray()
            .Select(g => g.GetProperty("GroupId").GetInt32()).Append(0).ToHashSet();
        var list = Targets(root).Where(t => active.Contains(t.Group)).ToArray();
        var protectedSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "mysql", "sys", "performance_schema", "information_schema" };
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in list)
        {
            if (protectedSchemas.Contains(t.Database) || t.Host is not ("127.0.0.1" or "localhost" or "::1") ||
                t.Writer.Length > 29)
                throw new InvalidDataException("Local targets require distinct accounts.");
            string template = Path.Combine(root,"Config","LogServer."+t.Scope+".json");
            if (File.Exists(template))
            {
                var options = CollectorOptions.Load(template);
                if (options.GroupId!=t.Group || options.ExpectedDatabase!=t.Database ||
                    options.ConnectionStringEnvironment!=t.Prefix+"_CONNECTION")
                    throw new InvalidDataException("Collector template and topology mismatch.");
            }
            Console.WriteLine($"[{t.Scope}] {t.Host}:{t.Port}/{t.Database} writer={t.Writer} reader={t.Reader}");
        }
        return list;
    }

    private static async Task<LocalPlan> InspectLocal(Target t,string requestedHost,bool update,CancellationToken ct)
    {
        var admin = Dba(t);
        admin.Database = "";
        await using var db = new MySqlConnection(admin.ConnectionString);
        await db.OpenAsync(ct);
        using var origin = new MySqlCommand("SELECT SUBSTRING_INDEX(USER(),'@',-1)",db);
        string observed = (string)(await origin.ExecuteScalarAsync(ct))!;
        string host = requestedHost=="auto" ? observed : requestedHost;
        Console.WriteLine($"[{t.Scope}] MySQL client host={observed}");
        if (!Regex.IsMatch(host,@"\A[A-Za-z0-9][A-Za-z0-9.:-]{0,254}\z") ||
            !string.Equals(host,observed,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Exact MySQL client host required.");

        if (await Number(db,"SELECT @@GLOBAL.partial_revokes",ct)!=0)
            throw new InvalidDataException("Escaped database grants require partial_revokes OFF.");
        int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
        var missing = new List<string>();
        foreach (string role in LocalRoles)
        {
            Console.WriteLine($"[{t.Scope}] Check {role} account");
            var user = Connection(t,role);
            if (string.IsNullOrEmpty(user.Password)) throw new InvalidDataException("Password required.");
            if (user.UserID == admin.UserID)
            {
                user.Database="";
                await using var shared = new MySqlConnection(user.ConnectionString);
                await shared.OpenAsync(ct);
                continue; // Existing administrator: never change its grants or password.
            }
            using var exists = new MySqlCommand("SELECT Host FROM mysql.user WHERE User=@name",db);
            exists.Parameters.AddWithValue("@name",user.UserID);
            var hosts = new List<string>();
            using (var rows = await exists.ExecuteReaderAsync(ct))
                while (await rows.ReadAsync(ct)) hosts.Add(rows.GetString(0));
            if (hosts.Count==0 && !update) { missing.Add(role); continue; }
            if (!hosts.Contains(host,StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Existing user has a different host or update requires an existing account.");
            // Authenticate before any changes. Never rotate or grant to an existing account.
            user.Database="";
            await using var login = new MySqlConnection(user.ConnectionString);
            await login.OpenAsync(ct);
            using var who = new MySqlCommand("SELECT CURRENT_USER()",login);
            if (!string.Equals((string?)await who.ExecuteScalarAsync(ct),user.UserID+"@"+host,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected MySQL account.");
            using var grants = new MySqlCommand("SHOW GRANTS FOR CURRENT_USER",login);
            using var reader = await grants.ExecuteReaderAsync(ct);
            var rules = new List<string>();
            while (await reader.ReadAsync(ct)) rules.Add(reader.GetString(0));
            if (!GrantPolicy(rules,t.Database,role=="writer",caseMode)) throw new InvalidDataException("Review existing grants.");
        }
        if (!await Exists(db,t.Database,ct))
        {
            if (update) throw new InvalidDataException("Initialize missing LogDB first.");
            return new(t,host,true,false,missing.ToArray());
        }
        await db.ChangeDatabaseAsync(t.Database,ct);
        var tables = await Tables(db,ct);
        if (await Number(db,"SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_type<>'BASE TABLE') + (SELECT COUNT(*) FROM information_schema.triggers WHERE trigger_schema=DATABASE()) + (SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema=DATABASE()) + (SELECT COUNT(*) FROM information_schema.events WHERE event_schema=DATABASE())",ct)!=0)
            throw new InvalidDataException("Unexpected database objects.");
        var numeric = NumericLogProjection.Tables(t.Group).ToArray();
        if (tables.Except(Required(t).Concat(numeric),StringComparer.Ordinal).Any())
            throw new InvalidDataException("Unexpected tables. Review existing schema.");
        if (tables.Count>0 || update) await Scope(db,t,ct);
        if (tables.Contains("log_schema_features") &&
            await Number(db,"SELECT COUNT(*) FROM log_schema_features WHERE feature_name='economy' AND feature_version<>2",ct)!=0)
            throw new InvalidDataException("Unexpected economy marker.");
        bool ready = numeric.Any(tables.Contains);
        if (ready)
        {
            if (!numeric.All(tables.Contains) || !Required(t).All(tables.Contains) ||
                !await NumericLogProjection.IsReadyAsync(db,null,t.Group,ct))
                throw new InvalidDataException("Partial numeric migration. Inspect before retry.");
            await NumericLogMigration.VerifyAsync(db,t.Options,ct);
        }
        return new(t,host,false,ready,missing.ToArray());
    }

    private static async Task VerifyLocal(Target t,CancellationToken ct)
    {
        if (!await CheckUsers(t,ct) || !await Status(t,ct))
            throw new InvalidDataException("Check accounts, schema and partitions.");
        foreach (string role in LocalRoles)
            await new MySqlLogStore(t.Options with { RequireNumericProjection=true },
                Connection(t,role).ConnectionString).VerifyTablesAsync(ct);
        await using var db = await LogDbReadAccess.Open(t.Options,ct);
        if (!await NumericLogProjection.IsReadyAsync(db,null,t.Group,ct)) throw new InvalidDataException();
        await NumericLogMigration.VerifyAsync(db,t.Options,ct);
        Console.WriteLine($"[OK] {t.Scope} / {t.Database}");
    }

    private static async Task ApplyLocal(LocalPlan plan,string root,string mode,CancellationToken ct)
    {
        var t = plan.Db;
        using var journal = StartJournal(root,t.Options,"--local-logdb",mode);
        if (plan.Create)
        {
            var cs = Dba(t);
            cs.Database="";
            await using var admin = new MySqlConnection(cs.ConnectionString);
            await admin.OpenAsync(ct);
            await Exec(admin,$"CREATE DATABASE `{t.Database}` CHARACTER SET utf8mb4",ct);
        }
        Console.WriteLine($"[{t.Scope}] Provision and verify schema");
        if (!plan.Numeric)
        {
            await LogDbProvisioner.RunAsync(t.Options,ct);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var start = new DateOnly(today.Year,today.Month,1);
            await NumericLogMigration.PrepareAsync(t.Options,start,NumericPartitionPolicy.Target(true,today,14,3),ct);
        }
        else await new MySqlLogStore(t.Options with { RequireNumericProjection=true },Dba(t).ConnectionString).VerifyTablesAsync(ct);
        if (t.Group>0) await NumericLogMigration.CoverageAsync(t.Options,14,3,true,ct);
        foreach (string role in plan.NewRoles)
        {
            Console.WriteLine($"[{t.Scope}] Create {role} at {plan.Host}");
            await CreateUser(t,role,plan.Host,ct);
        }
        await VerifyLocal(t,ct);
        journal.Complete(true);
    }

    internal static async Task<int> LocalAsync(string[] args)
    {
        if (args.Length<4 || args[^2]!="--server-root") throw new ArgumentException();
        string root=Path.GetFullPath(args[^1]), mode=args[1];
        bool write=mode is "initialize" or "update";
        if (write ? args.Length!=7 || args[3]!="--apply" || args[4]!="--offline"
                  : args.Length!=4 || mode is not ("plan" or "validate")) throw new ArgumentException();
        var targets=ActiveLocal(root);
        if (mode=="plan") return 0;
        using var timer=new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var ct=timer.Token;
        string stage="preparation";
        try
        {
            if (!write)
            {
                foreach (var t in targets) { stage=t.Scope+" validation"; await VerifyLocal(t,ct); }
                return 0;
            }
            using var guard=LogDbCommands.AcquireOfflineDirectory(root,targets[0].Options,Path.Combine(root,"Config"));
            string plans=Path.Combine(root,"LogServerPlans");
            if (Directory.Exists(plans) && Directory.EnumerateDirectories(plans).Any(p=>File.Exists(Path.Combine(p,"RunState","Stack.lock"))))
                throw new InvalidOperationException("Active plan.");
            var work=new List<LocalPlan>();
            foreach (var t in targets)
            {
                stage=t.Scope+" preflight";
                var item=await InspectLocal(t,args[2],mode=="update",ct);
                Console.WriteLine($"[{t.Scope}] createDB={item.Create} numericReady={item.Numeric} newAccounts={item.NewRoles.Length}");
                work.Add(item);
            }
            foreach (var item in work)
            {
                stage=item.Db.Scope+" "+mode;
                await ApplyLocal(item,root,mode,ct);
            }
            return 0;
        }
        catch (Exception ex)
        {
            string code=ex is MySqlException sql ? " MySQL="+sql.Number : "";
            if (ex is InvalidDataException && ex.Message is
                "Exact MySQL client host required." or "Escaped database grants require partial_revokes OFF." or
                "Dedicated account required." or "Existing user has a different host or update requires an existing account." or
                "Review existing grants." or "Initialize missing LogDB first." or
                "Unexpected database objects." or "Unexpected tables. Review existing schema." or
                "Partial numeric migration. Inspect before retry." or "Unexpected economy marker.")
                Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"[FAIL] {stage} {ex.GetType().Name}{code}. Check credentials, host, grants and schema. Inspect any partial DDL before retry.");
            return 1;
        }
    }
}
