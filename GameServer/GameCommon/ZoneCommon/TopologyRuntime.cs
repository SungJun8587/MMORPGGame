// CFG01-04: opt-in topology snapshot. Existing configuration paths are unchanged when not selected.
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Game.ZoneCommon;

public static class TopologyRuntime
{
    private static IReadOnlyDictionary<string, string>? _snapshot;
    public static bool Enabled => _snapshot != null;
    public static bool DockerDevelopmentEnabled { get; private set; }
    public static bool SplitAccountEnabled { get; private set; }
    public static bool ManagedDatabaseNamesEnabled { get; private set; }
    public static bool GroupClaimDiagnosticEnabled { get; private set; }
    public static bool ConcurrentProcessRehearsalEnabled { get; private set; }
    public static Guid ConcurrentAnchorOwner { get; private set; }
    public static IReadOnlyList<TopologyScope> AccountTicketRoutes { get; private set; } = Array.Empty<TopologyScope>();
    public static TopologyScope? Scope { get; private set; }
    public static string? Instance { get; private set; }
    internal static Core.Util.LogSettings? LoggingSettings { get; private set; }
    internal static Core.EventLog.EventLogOptions? EventLoggingSettings { get; private set; }
    public static string? Read(string path)
        => _snapshot != null && _snapshot.TryGetValue(Path.GetFileName(path), out var value) ? value : null;

    private static InvalidDataException Bad(string field) => new("Invalid topology: " + field);
    private static JsonObject Obj(JsonNode? n, string field) => n as JsonObject ?? throw Bad(field);
    private static JsonArray Arr(JsonNode? n, string field) => n as JsonArray ?? throw Bad(field);
    private static string Str(JsonNode? n, string field)
        => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : throw Bad(field);
    private static int Num(JsonNode? n, string field, int min = 1, int max = int.MaxValue)
        => n is JsonValue v && v.TryGetValue<int>(out int i) && i >= min && i <= max ? i : throw Bad(field);
    private static bool Bool(JsonNode? n, string field)
        => n is JsonValue v && v.TryGetValue<bool>(out bool b) ? b : throw Bad(field);
    private static JsonObject Load(string dir, string name)
    {
        // Reject duplicate JSON properties instead of silently accepting the last value.
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, name)));
        CheckDuplicates(doc.RootElement);
        var obj = Obj(JsonNode.Parse(doc.RootElement.GetRawText()), name);
        if (Num(obj["SchemaVersion"], name + ".SchemaVersion") != 1) throw Bad(name + ".SchemaVersion");
        return obj;
    }
    private static void CheckDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in element.EnumerateObject())
            {
                if (!names.Add(p.Name)) throw Bad("duplicate JSON property");
                CheckDuplicates(p.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var v in element.EnumerateArray()) CheckDuplicates(v);
    }
    private static JsonObject Reference(JsonObject registry, JsonNode? id, string field)
        => Obj(registry[Str(id, field)], field);
    private static string Env(JsonNode? value, string field, bool required, bool preview)
    {
        string name = Str(value, field);
        if (preview) return "";
        string result = Environment.GetEnvironmentVariable(name) ?? "";
        if (required && string.IsNullOrWhiteSpace(result)) throw Bad(field + " environment variable missing");
        return result;
    }
    private static void CheckDb(JsonObject db)
    {
        Str(db["Host"], "MySql.Host"); Num(db["Port"], "MySql.Port", 1, 65535);
        Str(db["Database"], "MySql.Database"); Str(db["User"], "MySql.User");
        Str(db["PasswordEnv"], "MySql.PasswordEnv");
    }
    private static void CheckRedis(JsonObject redis)
    {
        Str(redis["Host"], "Redis.Host"); Num(redis["Port"], "Redis.Port", 1, 65535);
        Num(redis["Database"], "Redis.Database", 0, 15);
        if (redis["PasswordEnv"] != null) Str(redis["PasswordEnv"], "Redis.PasswordEnv");
    }
    // Docker Desktop development only. No arbitrary remote endpoints or production opt-in.
    private static bool DockerDevelopment(JsonObject? development, bool split, bool managed)
    {
        if (development?["EnableDockerDevelopment"] == null ||
            !Bool(development["EnableDockerDevelopment"], "EnableDockerDevelopment")) return false;
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("MMORPG_DOCKER_DEVELOPMENT") != "1" ||
            !split || !managed ||
            (development["EnableProcessRehearsal"] != null && Bool(development["EnableProcessRehearsal"], "EnableProcessRehearsal")) ||
            (development["EnableConcurrentProcessRehearsal"] != null && Bool(development["EnableConcurrentProcessRehearsal"], "EnableConcurrentProcessRehearsal")))
            throw Bad("Docker development requires Linux, explicit opt-in, managed split databases and no process rehearsal");
        return true;
    }
    private static bool DevelopmentStoreHost(string host, bool docker)
        => host == "127.0.0.1" || (docker && host == "host.docker.internal");

    private static void RequireDevDatabase(JsonObject db, bool managed, string expected, bool docker)
    {
        if (managed)
        {
            if (!DevelopmentStoreHost(Str(db["Host"], "MySql.Host"), docker) ||
                Str(db["Database"], "MySql.Database") != expected)
                throw Bad("managed database requires approved development host and exact name " + expected);
            return;
        }
        // Naming is a deliberate extra tripwire, not proof of physical isolation.
        if (!Str(db["Database"], "MySql.Database").EndsWith("_cfg05_dev", StringComparison.OrdinalIgnoreCase))
            throw Bad("split development requires isolated database name ending _cfg05_dev");
    }

    // Dedicated live-process rehearsal only: exact disposable endpoints and
    // names, loopback ports and diagnostic (no gameplay). Concurrent mode is separately gated.
    // This is not authorization for a managed DB or for concurrent writers.
    private static bool ProcessRehearsal(JsonObject? development, bool split, bool managed,
        bool diagnostic, JsonObject infra, JsonObject topology, JsonObject secrets, string dir, string scopedRoot)
    {
        if (development?["EnableProcessRehearsal"] == null ||
            !Bool(development["EnableProcessRehearsal"], "EnableProcessRehearsal")) return false;
        if (!split || managed || !diagnostic || string.IsNullOrEmpty(scopedRoot) ||
            !string.Equals(Path.GetFullPath(scopedRoot), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dir))!, "ScopedRecovery"), StringComparison.OrdinalIgnoreCase))
            throw Bad("process rehearsal requires isolated diagnostic configuration");
        ScopedRecoveryPaths.VerifyNoAlias(dir);
        var mysql = Obj(infra["MySql"], "MySql");
        var redis = Obj(infra["Redis"], "Redis");
        var global = Obj(topology["Global"], "Global");
        void Db(JsonObject db, string name, string env)
        {
            if (Str(db["Host"], "Host") != "127.0.0.1" || Num(db["Port"], "Port") != 23306 ||
                Str(db["Database"], "Database") != name || Str(db["User"], "User") != "recovery_test" ||
                Str(db["PasswordEnv"], "PasswordEnv") != env)
                throw Bad("process rehearsal MySQL must be the disposable test endpoint");
        }
        void Rd(JsonObject db, int index)
        {
            if (Str(db["Host"], "Host") != "127.0.0.1" || Num(db["Port"], "Port") != 26379 ||
                Num(db["Database"], "Database", 0, 15) != index || db["PasswordEnv"] != null)
                throw Bad("process rehearsal Redis must be the disposable test endpoint");
        }
        Db(Reference(mysql, global["GlobalDB"], "GlobalDB"), "cfg32_process_account_cfg05_dev", "CFG32_PROCESS_ACCOUNT_PASSWORD");
        Rd(Reference(redis, global["Redis"], "GlobalRedis"), 0);
        if (Str(Obj(global["AccountServer"], "AccountServer")["Endpoint"], "Endpoint") != "https://localhost:17443" ||
            Str(Obj(global["PatchServer"], "PatchServer")["Endpoint"], "Endpoint") != "http://127.0.0.1:15080" ||
            Str(secrets["AccountAuthSecretEnv"], "AccountAuthSecretEnv") != "CFG32_PROCESS_AUTH" ||
            Str(secrets["GatewayKeyEnv"], "GatewayKeyEnv") != "CFG32_PROCESS_GATEWAY" ||
            Str(secrets["ZoneAuthSecretEnv"], "ZoneAuthSecretEnv") != "CFG32_PROCESS_ZONE")
            throw Bad("process rehearsal requires exact isolated ports and secret names");
        var routes = new HashSet<int>();
        foreach (var node in Arr(topology["Groups"], "Groups"))
        {
            var group = Obj(node, "Group");
            int gid = Num(group["GroupId"], "GroupId", 1, 2);
            Db(Reference(mysql, group["GameDB"], "GameDB"), $"cfg32_process_g{gid}_cfg05_dev", $"CFG32_PROCESS_GAME{gid}_PASSWORD");
            Rd(Reference(redis, group["Redis"], "Redis"), gid);
            foreach (var channelNode in Arr(group["Channels"], "Channels"))
            {
                var ch = Obj(channelNode, "Channel");
                int cid = Num(ch["ChannelId"], "ChannelId", 1, gid == 1 ? 2 : 1);
                int id = gid * 100 + cid;
                int offset = gid == 1 ? cid - 1 : 20;
                var gateways = Arr(ch["Gateways"], "Gateways");
                var zones = Arr(ch["Zones"], "Zones");
                if (!routes.Add(id) || gateways.Count != 1 || zones.Count != 1) throw Bad("invalid rehearsal route inventory");
                var gw = Obj(gateways[0], "Gateway");
                if (Num(gw["GatewayId"], "GatewayId") != id ||
                    Num(gw["ClientPort"], "ClientPort") != 17000 + offset ||
                    Num(gw["ZonePort"], "ZonePort") != 17100 + offset ||
                    Str(gw["Host"], "Host") != "127.0.0.1" ||
                    Str(gw["ClientBind"], "ClientBind") != "127.0.0.1" ||
                    Str(gw["ZoneBind"], "ZoneBind") != "127.0.0.1")
                    throw Bad("invalid rehearsal route endpoints");
            }
        }
        if (!routes.SetEquals(new[] { 101, 102, 201 })) throw Bad("missing rehearsal route");
        return true;
    }

    private static bool ConcurrentRehearsal(JsonObject? development, bool rehearsal, out Guid[] anchors)
    {
        anchors = Array.Empty<Guid>();
        if (development?["EnableConcurrentProcessRehearsal"] == null ||
            !Bool(development["EnableConcurrentProcessRehearsal"], "EnableConcurrentProcessRehearsal")) return false;
        if (!rehearsal) throw Bad("concurrent rehearsal requires disposable process rehearsal");
        var values = Arr(development["ConcurrentGuardOwners"], "ConcurrentGuardOwners");
        if (values.Count != 2) throw Bad("two group guard owners required");
        anchors = values.Select(v => Guid.TryParseExact(Str(v, "ConcurrentGuardOwners"), "N", out var id) && id != Guid.Empty
            ? id : throw Bad("invalid fixture guard owner")).ToArray();
        if (anchors[0] == anchors[1]) throw Bad("group guard owners must differ");
        return true;
    }

    private static string RedisTarget(JsonObject redis)
        => $"{Str(redis["Host"], "Redis.Host")}:{Num(redis["Port"], "Redis.Port", 1, 65535)}/{Num(redis["Database"], "Redis.Database", 0, 15)}";

    private static string MySql(JsonObject db, JsonObject defaults, bool preview, bool managed = false)
    {
        CheckDb(db);
        var b = new DbConnectionStringBuilder
        {
            ["Server"] = Str(db["Host"], "MySql.Host"),
            ["Port"] = Num(db["Port"], "MySql.Port", 1, 65535),
            ["Database"] = Str(db["Database"], "MySql.Database"),
            ["User ID"] = Str(db["User"], "MySql.User"),
            ["Password"] = Env(db["PasswordEnv"], "MySql.PasswordEnv", true, preview),
            ["MaximumPoolSize"] = Num(defaults["MaximumPoolSize"], "MaximumPoolSize"),
            ["ConnectionTimeout"] = Num(defaults["ConnectionTimeout"], "ConnectionTimeout"),
            ["DefaultCommandTimeout"] = Num(defaults["DefaultCommandTimeout"], "DefaultCommandTimeout")
        };
        if (managed) b["SslMode"] = "Required";
        return b.ConnectionString;
    }
    private static string Redis(JsonObject db, bool preview)
    {
        CheckRedis(db);
        string host = Str(db["Host"], "Redis.Host");
        if (host.Contains(',') || host.Contains('=') || host.Contains(':')) throw Bad("Redis.Host (IPv4/DNS only)");
        string connection = $"{host}:{Num(db["Port"], "Redis.Port", 1, 65535)},defaultDatabase={Num(db["Database"], "Redis.Database", 0, 15)},abortConnect=false";
        if (db["PasswordEnv"] != null)
        {
            string password = Env(db["PasswordEnv"], "Redis.PasswordEnv", true, preview);
            if (password.Contains(',') || password.Contains('\r') || password.Contains('\n')) throw Bad("Redis password format");
            connection += ",password=" + password;
        }
        return connection;
    }

    // Only these per-launch filesystem controls may pass through topology parsing.
    private static readonly HashSet<string> LaunchControlKeys = new(StringComparer.Ordinal)
        { "ready-status-file", "shutdown-status-file", "shutdown-request-file" };

    private static string[] ExtractLaunchControls(string[] argv, out string[] remaining)
    {
        var controls = new List<string>();
        var rest = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < argv.Length; i++)
        {
            string arg = argv[i];
            int eq = arg.IndexOf('=');
            string key = arg.StartsWith("--", StringComparison.Ordinal)
                ? (eq < 0 ? arg[2..] : arg[2..eq]) : "";
            if (!LaunchControlKeys.Contains(key)) { rest.Add(arg); continue; }
            string path = eq >= 0 ? arg[(eq + 1)..] :
                i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? argv[++i] : throw Bad("launch control path");
            if (!used.Add(key) || !Path.IsPathFullyQualified(path) ||
                !paths.Add(Path.GetFullPath(path))) throw Bad("duplicate or invalid launch control path");
            controls.Add("--" + key + "=" + Path.GetFullPath(path));
        }
        remaining = rest.ToArray();
        return controls.ToArray();
    }

    public static bool TryPrepareAccount(ref string[] argv, out bool preview)
    {
        preview = false;
        bool requested = argv.Any(a => a == "--topology-dir" || a.StartsWith("--topology-dir=", StringComparison.Ordinal) || a == "--validate-topology");
        if (!requested) return true;
        try
        {
            if (Enabled) throw Bad("already initialized");
            string[] controls = ExtractLaunchControls(argv, out argv);
            string? dir = null;
            for (int j = 0; j < argv.Length; j++)
            {
                string a = argv[j];
                if (a == "--validate-topology" && !preview) { preview = true; continue; }
                if (dir != null) throw Bad("unexpected AccountServer argument");
                if (a.StartsWith("--topology-dir=", StringComparison.Ordinal)) dir = a["--topology-dir=".Length..];
                else if (a == "--topology-dir" && j + 1 < argv.Length) dir = argv[++j];
                else throw Bad("unexpected AccountServer argument");
            }
            if (string.IsNullOrWhiteSpace(dir)) throw Bad("topology-dir");
            dir = Path.GetFullPath(dir);
            var infra = Load(dir, "Infrastructure.json");
            var topology = Load(dir, "ServerTopology.json");
            var defaults = Load(dir, "ServerDefaults.json");
            var secrets = Load(dir, "ServerSecrets.json");
            var global = Obj(topology["Global"], "Global");
            var accountDb = Reference(Obj(infra["MySql"], "MySql"), global["GlobalDB"], "Global.GlobalDB");
            var redis = Reference(Obj(infra["Redis"], "Redis"), global["Redis"], "Global.Redis");
            var accountDefaults = Obj(defaults["AccountServer"], "AccountServer");
            var logging = ServerLogging.Read(defaults, "AccountServer");
            bool split = defaults["Development"] != null && Bool(Obj(defaults["Development"], "Development")["EnableSplitAccountDatabase"], "EnableSplitAccountDatabase");
            var development = defaults["Development"] as JsonObject;
            bool managed = development?["EnableManagedDatabaseNames"] != null &&
                Bool(development["EnableManagedDatabaseNames"], "EnableManagedDatabaseNames");
            if (managed && !split) throw Bad("managed database names require split development");
            bool docker = DockerDevelopment(development, split, managed);
            bool claimDiagnostic = development?["EnableGroupClaimDiagnostic"] != null &&
                Bool(development["EnableGroupClaimDiagnostic"], "EnableGroupClaimDiagnostic");
            string scopedRoot = development?["ScopedRecoveryRoot"]?.GetValue<string>() ?? "";
            if (claimDiagnostic && !split) throw Bad("group claim diagnostic requires split development");
            if (!string.IsNullOrEmpty(scopedRoot) && (!split || !Path.IsPathFullyQualified(scopedRoot)))
                throw Bad("scoped recovery requires split development and an absolute root");
            bool rehearsal = ProcessRehearsal(development, split, managed, claimDiagnostic, infra, topology, secrets, dir, scopedRoot);
            bool concurrent = ConcurrentRehearsal(development, rehearsal, out var anchors);
            string endpoint = Str(Obj(global["AccountServer"], "AccountServer")["Endpoint"], "AccountServer.Endpoint");
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsLoopback || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                throw Bad("local HTTPS AccountServer endpoint required");

            // Validate the entire configuration through the normal gateway preview. No DB/Redis connection.
            var candidates = (from g in Arr(topology["Groups"], "Groups").Select(n => Obj(n, "Group"))
                              where Bool(g["Enabled"], "Group.Enabled")
                              from c in Arr(g["Channels"], "Channels").Select(n => Obj(n, "Channel"))
                              where Bool(c["Enabled"], "Channel.Enabled")
                              from w in Arr(c["Gateways"], "Gateways").Select(n => Obj(n, "Gateway"))
                              select (Group: Num(g["GroupId"], "GroupId"), Channel: Num(c["ChannelId"], "ChannelId"), Gateway: Num(w["GatewayId"], "GatewayId"))).ToArray();
            if (candidates.Length == 0) throw Bad("no active Gateway");
            var entry = candidates[0];
            string[] check = { "--topology-dir", dir, "--group", entry.Group.ToString(CultureInfo.InvariantCulture),
                "--channel", entry.Channel.ToString(CultureInfo.InvariantCulture), "--gateway", entry.Gateway.ToString(CultureInfo.InvariantCulture), "--validate-topology" };
            if (!TryPrepare("GatewayServer", ref check, out _)) return false;
            if (concurrent && candidates.Length != 3) throw Bad("concurrent rehearsal requires all three routes");
            if (!preview && (!split || candidates.Length != (concurrent ? 3 : 1) || (!rehearsal && (entry.Group != 1 || entry.Channel != 1))))
                throw Bad("AccountServer split development requires one active group1/channel1 Gateway");
            if (Str(accountDefaults["TicketProvider"], "TicketProvider") != "Redis") throw Bad("topology AccountServer requires Redis tickets");
            int ttl = Num(accountDefaults["TokenTtlSec"], "TokenTtlSec", 1, 30 * 24 * 3600);
            if (!preview)
            {
                RequireDevDatabase(accountDb, managed, "GlobalDB", docker);
                if (!DevelopmentStoreHost(Str(redis["Host"], "Redis.Host"), docker)) throw Bad("split development Redis requires approved development host");
            }
            string conn = MySql(accountDb, Obj(infra["MySqlDefaults"], "MySqlDefaults"), preview, managed);
            string ticketRedis = Redis(redis, preview);
            string secret = Env(secrets["AccountAuthSecretEnv"], "AccountAuthSecretEnv", true, preview);
            string key = Env(secrets["GatewayKeyEnv"], "GatewayKeyEnv", true, preview);
            if (!preview && (secret.Length < 32 || key.Length < 32 || secret == key)) throw Bad("distinct AccountServer secrets required");
            Console.WriteLine("[Topology] AccountServer central DB and global Redis ticket reference validated.");
            if (preview) return true;
            var scope = new TopologyScope(entry.Group, entry.Channel, entry.Gateway);
            var heartbeat = Obj(defaults["Heartbeat"]?.DeepClone(), "Heartbeat");
            heartbeat["RedisConnection"] = ticketRedis;
            var settings = new JsonObject
            {
                ["Urls"] = endpoint,
                ["Account"] = new JsonObject
                {
                    ["GameDB"] = conn, ["AuthSecret"] = secret, ["GatewayKey"] = key,
                    ["TicketOnly"] = true, ["TokenTtlSec"] = ttl,
                    ["TicketProvider"] = "Redis", ["TicketRedis"] = ticketRedis, ["TicketScope"] = scope.TicketScope
                },
                ["World"] = new JsonObject { ["Enabled"] = false }
            };
            _snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["AccountServer.appsettings.json"] = settings.ToJsonString(),
                ["ServerHeartbeat.json"] = heartbeat.ToJsonString()
            };
            Scope = scope;
            ConcurrentProcessRehearsalEnabled = concurrent;
            AccountTicketRoutes = candidates.Select(x => new TopologyScope(x.Group, x.Channel, x.Gateway)).ToArray();
            SplitAccountEnabled = true;
            ManagedDatabaseNamesEnabled = managed;
            DockerDevelopmentEnabled = docker;
            GroupClaimDiagnosticEnabled = claimDiagnostic;
            LoggingSettings = logging;
            EventLoggingSettings = ServerEventLogging.Read(defaults, "AccountServer");
            argv = controls;
            return true;
        }
        catch (Exception e) when (e is InvalidDataException || e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException || e is ArgumentException || e is FormatException || e is OverflowException)
        {
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : "[Topology] Account configuration rejected: " + e.GetType().Name);
            return false;
        }
    }

    public static bool TryPreparePatch(ref string[] argv, out bool preview)
    {
        preview = false;
        bool requested = argv.Any(a => a == "--topology-dir" || a.StartsWith("--topology-dir=", StringComparison.Ordinal) || a == "--validate-topology");
        if (!requested) return true;
        try
        {
            if (Enabled) throw Bad("already initialized");
            string? dir = null;
            for (int j = 0; j < argv.Length; j++)
            {
                string a = argv[j];
                if (a == "--validate-topology" && !preview) { preview = true; continue; }
                if (dir != null) throw Bad("unexpected PatchServer argument");
                if (a.StartsWith("--topology-dir=", StringComparison.Ordinal)) dir = a["--topology-dir=".Length..];
                else if (a == "--topology-dir" && j + 1 < argv.Length) dir = argv[++j];
                else throw Bad("unexpected PatchServer argument");
            }
            if (string.IsNullOrWhiteSpace(dir)) throw Bad("topology-dir");
            dir = Path.GetFullPath(dir);
            var topology = Load(dir, "ServerTopology.json");
            var defaults = Load(dir, "ServerDefaults.json");
            var global = Obj(topology["Global"], "Global");
            string endpoint = Str(Obj(global["PatchServer"], "PatchServer")["Endpoint"], "PatchServer.Endpoint");
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                throw Bad("PatchServer.Endpoint");
            var patch = Obj(Obj(defaults["PatchServer"], "PatchServer")["Patch"], "Patch");
            var logging = ServerLogging.Read(defaults, "PatchServer");
            string root = Path.GetFullPath(Str(patch["Root"], "Patch.Root"), Path.GetDirectoryName(dir)!);
            string release = Str(patch["Release"], "Patch.Release");
            if (release.Length != 64 || release.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')))
                throw Bad("Patch.Release requires the actual lowercase SHA-256 release ID");
            if (!preview && (!Directory.Exists(root) ||
                !File.Exists(Path.Combine(root, "releases", release, "release.json")) ||
                !File.Exists(Path.Combine(root, "releases", release, "release.sig"))))
                throw Bad("Patch release files not provisioned");
            Console.WriteLine("[Topology] PatchServer endpoint, root and release validated.");
            if (preview) return true;
            var settings = new JsonObject
            {
                ["Urls"] = endpoint,
                ["Patch"] = new JsonObject { ["Root"] = root, ["Release"] = release }
            };
            _snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PatchServer.appsettings.json"] = settings.ToJsonString()
            };
            LoggingSettings = logging;
            argv = Array.Empty<string>();
            return true;
        }
        catch (Exception e) when (e is InvalidDataException || e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException || e is ArgumentException || e is FormatException || e is OverflowException)
        {
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : "[Topology] Patch configuration rejected: " + e.GetType().Name);
            return false;
        }
    }

    // Only explicit --topology-dir opts in. All existing CLI switches retain legacy behavior.
    public static bool TryPrepare(string role, ref string[] argv, out bool preview)
    {
        preview = false;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "topology-dir", "group", "channel", "gateway", "zone", "validate-topology" };
        bool requested = argv.Any(a => keys.Any(key => a.Equals("--" + key, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("--" + key + "=", StringComparison.OrdinalIgnoreCase)));
        if (!requested) return true;
        try
        {
            if (Enabled) throw Bad("already initialized");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] controls = ExtractLaunchControls(argv, out argv);
            for (int i = 0; i < argv.Length; i++)
            {
                string a = argv[i];
                if (!a.StartsWith("--", StringComparison.Ordinal)) throw Bad("unexpected argument");
                int eq = a.IndexOf('=');
                string key = eq < 0 ? a[2..] : a.Substring(2, eq - 2);
                if (!keys.Contains(key)) throw Bad("unsupported topology argument");
                string val = eq >= 0 ? a[(eq + 1)..] :
                    key.Equals("validate-topology", StringComparison.OrdinalIgnoreCase) ? "true" :
                    i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal) ? argv[++i] : throw Bad(key);
                if (!values.TryAdd(key, val)) throw Bad("duplicate argument");
            }
            string Get(string key) => values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw Bad(key);
            int Id(string key) => int.TryParse(Get(key), NumberStyles.None, CultureInfo.InvariantCulture, out int i) && i > 0 ? i : throw Bad(key);
            preview = values.TryGetValue("validate-topology", out var pv);
            if (preview && pv != "true") throw Bad("validate-topology");
            if (role != "GatewayServer" && role != "ZoneServer") throw Bad("role");
            bool gateway = role == "GatewayServer";
            if (values.ContainsKey(gateway ? "zone" : "gateway")) throw Bad("role identifier");
            string dir = Path.GetFullPath(Get("topology-dir"));
            int groupId = Id("group"), channelId = Id("channel"), serverId = Id(gateway ? "gateway" : "zone");
            var infra = Load(dir, "Infrastructure.json");
            var topology = Load(dir, "ServerTopology.json");
            var defaults = Load(dir, "ServerDefaults.json");
            var secrets = Load(dir, "ServerSecrets.json");
            var logging = ServerLogging.Read(defaults, role);
            bool split = defaults["Development"] != null && Bool(Obj(defaults["Development"], "Development")["EnableSplitAccountDatabase"], "Development.EnableSplitAccountDatabase");
            var development = defaults["Development"] as JsonObject;
            bool managed = development?["EnableManagedDatabaseNames"] != null &&
                Bool(development["EnableManagedDatabaseNames"], "EnableManagedDatabaseNames");
            if (managed && !split) throw Bad("managed database names require split development");
            bool docker = DockerDevelopment(development, split, managed);
            bool claimDiagnostic = development?["EnableGroupClaimDiagnostic"] != null &&
                Bool(development["EnableGroupClaimDiagnostic"], "EnableGroupClaimDiagnostic");
            string scopedRoot = development?["ScopedRecoveryRoot"]?.GetValue<string>() ?? "";
            if (claimDiagnostic && !split) throw Bad("group claim diagnostic requires split development");
            if (!string.IsNullOrEmpty(scopedRoot) && (!split || !Path.IsPathFullyQualified(scopedRoot)))
                throw Bad("scoped recovery requires split development and an absolute root");
            bool rehearsal = ProcessRehearsal(development, split, managed, claimDiagnostic, infra, topology, secrets, dir, scopedRoot);
            bool concurrent = ConcurrentRehearsal(development, rehearsal, out var anchors);
            var mysql = Obj(infra["MySql"], "MySql");
            var redis = Obj(infra["Redis"], "Redis");
            var global = Obj(topology["Global"], "Global");
            var accountDb = Reference(mysql, global["GlobalDB"], "Global.GlobalDB");
            var globalRedis = Reference(redis, global["Redis"], "Global.Redis");
            CheckDb(accountDb); CheckRedis(globalRedis);
            if (managed) RequireDevDatabase(accountDb, true, "GlobalDB", docker);
            string accountEndpoint = Str(Obj(global["AccountServer"], "AccountServer")["Endpoint"], "AccountServer.Endpoint");
            if (!Uri.TryCreate(accountEndpoint, UriKind.Absolute, out var accountUri) || accountUri.Scheme != Uri.UriSchemeHttps) throw Bad("AccountServer.Endpoint");
            string patchEndpoint = Str(Obj(global["PatchServer"], "PatchServer")["Endpoint"], "PatchServer.Endpoint");
            if (!Uri.TryCreate(patchEndpoint, UriKind.Absolute, out var patchUri) ||
                (patchUri.Scheme != Uri.UriSchemeHttp && patchUri.Scheme != Uri.UriSchemeHttps))
                throw Bad("PatchServer.Endpoint");
            if (accountUri.Port == patchUri.Port) throw Bad("duplicate global service port");
            var groupIds = new HashSet<int>();
            var gatewayIds = new HashSet<int>();
            var ports = new HashSet<int> { accountUri.Port, patchUri.Port }; // deliberately conservative: no reused listening port, even on different hosts
            var dbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { Str(accountDb["Host"], "MySql.Host") + ":" + Num(accountDb["Port"], "MySql.Port", 1, 65535) + "/" + Str(accountDb["Database"], "MySql.Database") };
            var redisTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RedisTarget(globalRedis) };
            int activeChannels = 0, activeGateways = 0;
            JsonObject? selectedGroup = null, selectedChannel = null, selectedGateway = null, selectedZone = null;
            foreach (var gn in Arr(topology["Groups"], "Groups"))
            {
                var group = Obj(gn, "Group");
                int gid = Num(group["GroupId"], "GroupId");
                if (!groupIds.Add(gid)) throw Bad("duplicate GroupId");
                bool ge = Bool(group["Enabled"], "Group.Enabled");
                var db = Reference(mysql, group["GameDB"], "Group.GameDB");
                CheckDb(db);
                if (managed) RequireDevDatabase(db, true, FormattableString.Invariant($"GameDB{gid:D2}"), docker);
                if (!dbNames.Add(Str(db["Host"], "MySql.Host") + ":" + Num(db["Port"], "MySql.Port", 1, 65535) + "/" + Str(db["Database"], "MySql.Database"))) throw Bad("database reused across groups/account");
                var groupRedisTarget = Reference(redis, group["Redis"], "Group.Redis");
                CheckRedis(groupRedisTarget);
                if (!redisTargets.Add(RedisTarget(groupRedisTarget))) throw Bad("Redis database reused across global/groups");
                var channelIds = new HashSet<int>();
                foreach (var cn in Arr(group["Channels"], "Channels"))
                {
                    var ch = Obj(cn, "Channel");
                    int cid = Num(ch["ChannelId"], "ChannelId");
                    if (!channelIds.Add(cid)) throw Bad("duplicate ChannelId");
                    bool ce = Bool(ch["Enabled"], "Channel.Enabled");
                    if (ge && ce) activeChannels++;
                    bool selected = gid == groupId && cid == channelId;
                    var localGateways = new Dictionary<int, JsonObject>();
                    foreach (var gwNode in Arr(ch["Gateways"], "Gateways"))
                    {
                        var gw = Obj(gwNode, "Gateway");
                        int gwid = Num(gw["GatewayId"], "GatewayId", 1, short.MaxValue);
                        if (!gatewayIds.Add(gwid)) throw Bad("duplicate GatewayId");
                        localGateways.Add(gwid, gw);
                        if (ge && ce) activeGateways++;
                        Str(gw["Host"], "Gateway.Host"); Str(gw["ClientBind"], "Gateway.ClientBind"); Str(gw["ZoneBind"], "Gateway.ZoneBind");
                        if (!ports.Add(Num(gw["ClientPort"], "ClientPort", 1, 65535)) || !ports.Add(Num(gw["ZonePort"], "ZonePort", 1, 65535))) throw Bad("duplicate Gateway port");
                        if (selected && gateway && gwid == serverId) selectedGateway = gw;
                    }
                    if (localGateways.Count == 0) throw Bad("empty Gateways");
                    var zones = new HashSet<int>();
                    foreach (var zn in Arr(ch["Zones"], "Zones"))
                    {
                        var z = Obj(zn, "Zone");
                        int zid = Num(z["ZoneId"], "ZoneId");
                        if (zid != 1 || !zones.Add(zid)) throw Bad("only one Zone1 per channel in CFG04");
                        if (!localGateways.TryGetValue(Num(z["GatewayId"], "Zone.GatewayId"), out var gw)) throw Bad("Zone.GatewayId outside channel");
                        if (selected && !gateway && zid == serverId) { selectedZone = z; selectedGateway = gw; }
                    }
                    if (zones.Count == 0) throw Bad("empty Zones");
                    if (selected)
                    {
                        selectedGroup = group; selectedChannel = ch;
                        if (!preview && (!ge || !ce)) throw Bad("selected group/channel disabled");
                    }
                }
                if (channelIds.Count == 0) throw Bad("empty Channels");
            }
            if (selectedGroup == null || selectedChannel == null || selectedGateway == null || (!gateway && selectedZone == null)) throw Bad("server not registered");
            // The current recovery and ownership implementation is NOT channel-safe.
            // Validation may inspect future capacity, but execution must fail closed.
            if (concurrent && (activeChannels != 3 || activeGateways != 3)) throw Bad("concurrent rehearsal requires all three routes");
            if (!preview && ((!rehearsal && (groupId != 1 || channelId != 1)) || activeChannels != (concurrent ? 3 : 1) || activeGateways != (concurrent ? 3 : 1))) throw Bad("CFG04 runtime requires group 1/channel 1 and exactly one active channel and Gateway");
            if (!preview && (Str(selectedGateway["ClientBind"], "ClientBind") != "127.0.0.1" ||
                Str(selectedGateway["ZoneBind"], "ZoneBind") != "127.0.0.1" ||
                Str(selectedGateway["Host"], "Gateway.Host") != "127.0.0.1"))
                throw Bad("CFG04 development runtime is loopback-only");
            var groupDb = Reference(mysql, selectedGroup["GameDB"], "GameDB");
            var groupRedis = Reference(redis, selectedGroup["Redis"], "Group.Redis");
            if (split && !preview)
            {
                RequireDevDatabase(accountDb, managed, "GlobalDB", docker);
                RequireDevDatabase(groupDb, managed, FormattableString.Invariant($"GameDB{groupId:D2}"), docker);
                if (!accountUri.IsLoopback) throw Bad("split development AccountServer must be loopback");
                if (!DevelopmentStoreHost(Str(groupRedis["Host"], "Redis.Host"), docker) ||
                    !DevelopmentStoreHost(Str(globalRedis["Host"], "Redis.Host"), docker))
                    throw Bad("split development Redis requires approved development host");
            }
            var roleDefaults = Obj(defaults[role], role);
            _ = Obj(Obj(defaults["GatewayServer"], "GatewayServer")["Options"], "GatewayServer.Options");
            _ = Obj(Obj(defaults["ZoneServer"], "ZoneServer")["Options"], "ZoneServer.Options");
            var options = Obj(roleDefaults["Options"]?.DeepClone(), "Options");
            var features = Obj(roleDefaults["Features"]?.DeepClone(), "Features");
            var hb = Obj(defaults["Heartbeat"]?.DeepClone(), "Heartbeat");
            if (!preview && options["ProductionMode"] != null && Bool(options["ProductionMode"], "ProductionMode")) throw Bad("production requires CFG05+");
            if (!preview)
            {
                var world = Obj(features["World"], "Features.World");
                foreach (string field in new[] { "Endpoint", "Id", "Key", "StagingZoneEndpoint" })
                    if (world[field] != null) throw Bad("world directory runtime requires CFG05+");
                if (gateway && Obj(features["Session"], "Features.Session")["Namespace"] != null)
                    throw Bad("session namespace allocation requires CFG05+");
                if (options["ExperimentalOwnershipTransfer"] != null && Bool(options["ExperimentalOwnershipTransfer"], "ExperimentalOwnershipTransfer"))
                    throw Bad("ownership transfer requires CFG05+");
            }
            int ttl = Num(hb["TtlSeconds"], "Heartbeat.TtlSeconds"), interval = Num(hb["IntervalSeconds"], "Heartbeat.IntervalSeconds");
            if (ttl <= interval) throw Bad("Heartbeat TTL");
            Bool(hb["Enabled"], "Heartbeat.Enabled");
            hb["RedisConnection"] = Redis(globalRedis, preview || !Bool(hb["Enabled"], "Heartbeat.Enabled"));
            int selectedGatewayId = Num(selectedGateway["GatewayId"], "GatewayId");
            if (gateway)
            {
                options["IP"] = Str(selectedGateway["ClientBind"], "ClientBind");
                options["ZoneIP"] = Str(selectedGateway["ZoneBind"], "ZoneBind");
                options["Port"] = Num(selectedGateway["ClientPort"], "ClientPort", 1, 65535);
                options["ZonePort"] = Num(selectedGateway["ZonePort"], "ZonePort", 1, 65535);
                options["GameDB"] = MySql(groupDb, Obj(infra["MySqlDefaults"], "MySqlDefaults"), preview, managed);
                bool auth = Bool(options["RequireAccountAuth"], "RequireAccountAuth");
                // Split authentication is only enabled by the explicit isolated development switch.
                if (!preview && split && (!string.IsNullOrEmpty(options["SchemaDir"]?.GetValue<string>()) ||
                    !string.IsNullOrEmpty(options["PlayerJournalPath"]?.GetValue<string>())))
                    throw Bad("split development requires preprovisioned schema and no legacy write-behind journal");
                if (!preview && auth != split) throw Bad("RequireAccountAuth and EnableSplitAccountDatabase must agree");
                options["ZoneAuthSecret"] = Env(secrets["ZoneAuthSecretEnv"], "ZoneAuthSecretEnv", false, preview);
                options["AuthSecret"] = split ? "" : Env(secrets["AccountAuthSecretEnv"], "AccountAuthSecretEnv", false, preview);
                var account = Obj(features["Account"], "Features.Account");
                account["Endpoint"] = accountEndpoint;
                account["GatewayKey"] = Env(secrets["GatewayKeyEnv"], "GatewayKeyEnv", false, preview);
                if (!preview && (Bool(Obj(features["World"], "Features.World")["EnableAccountClaims"], "EnableAccountClaims") ||
                    features["StartupGuard"] != null))
                    throw Bad("distributed ownership/recovery activation requires CFG07+");
                if (!preview && (Bool(Obj(features["Session"], "Features.Session")["SingleAccountSession"], "SingleAccountSession") != split ||
                    Bool(account["TicketOnly"], "TicketOnly") != split))
                    throw Bad("split development requires ticket-only authentication and single local account session");
                if (split)
                {
                    if (!auth || !Bool(Obj(features["Session"], "Features.Session")["SingleAccountSession"], "SingleAccountSession") ||
                        !Bool(account["TicketOnly"], "TicketOnly"))
                        throw Bad("split development requires authentication, ticket-only and single session");
                    if (!preview && (options["ZoneAuthSecret"]!.GetValue<string>().Length < 32 ||
                        account["GatewayKey"]!.GetValue<string>().Length < 32))
                        throw Bad("split development requires 32-character Zone/Gateway secrets");
                    features["StartupGuard"] = new JsonObject
                    {
                        ["RedisEnabled"] = true, ["WorldId"] = groupId, ["GatewayId"] = selectedGatewayId,
                        ["Host"] = Str(groupRedis["Host"], "Redis.Host"), ["Port"] = Num(groupRedis["Port"], "Redis.Port", 1, 65535),
                        ["DbIndex"] = Num(groupRedis["Database"], "Redis.Database", 0, 15), ["UserId"] = "",
                        ["Password"] = groupRedis["PasswordEnv"] == null ? "" : Env(groupRedis["PasswordEnv"], "Redis.PasswordEnv", true, preview)
                    };
                }
            }
            else
            {
                options["ZoneId"] = serverId;
                options["ServerNode"] = new JsonArray(new JsonObject
                {
                    ["ID"] = selectedGatewayId, ["Name"] = "GatewayServer",
                    ["IP"] = Str(selectedGateway["Host"], "Gateway.Host"),
                    ["Port"] = Num(selectedGateway["ZonePort"], "ZonePort", 1, 65535)
                });
                options["AuthSecret"] = Env(secrets["ZoneAuthSecretEnv"], "ZoneAuthSecretEnv", split, preview);
                if (!preview && split && options["AuthSecret"]!.GetValue<string>().Length < 32) throw Bad("split development Zone secret");
                var admission = Obj(features["Admission"], "Features.Admission");
                admission["WorldId"] = groupId;
                admission["Host"] = Str(groupRedis["Host"], "Redis.Host");
                admission["Port"] = Num(groupRedis["Port"], "Redis.Port", 1, 65535);
                admission["DbIndex"] = Num(groupRedis["Database"], "Redis.Database", 0, 15);
                admission["UserId"] = "";
                admission["Password"] = groupRedis["PasswordEnv"] != null ? Env(groupRedis["PasswordEnv"], "Redis.PasswordEnv", true, preview || !Bool(admission["Enabled"], "Admission.Enabled")) : "";
                var multi = Obj(features["MultiGateway"], "MultiGateway");
                if (!preview && (Bool(admission["Enabled"], "Admission.Enabled") || Bool(multi["EnableGameplay"], "EnableGameplay") ||
                    Bool(multi["EnableDiscovery"], "EnableDiscovery") || multi["SecondaryGateways"]?.GetValue<string>() != ""))
                    throw Bad("multi-gateway/admission requires CFG05+");
            }
            Console.WriteLine($"[Topology] {role} Group={groupId} Channel={channelId} Gateway={selectedGatewayId} Server={serverId} GameDB={Str(selectedGroup["GameDB"], "GameDB")} Redis={Str(selectedGroup["Redis"], "Redis")} activeChannels={activeChannels} activeGateways={activeGateways}");
            var scope = new TopologyScope(groupId, channelId, selectedGatewayId);
            if (rehearsal && (!string.IsNullOrEmpty(options["PlayerJournalPath"]?.GetValue<string>()) ||
                !string.IsNullOrEmpty(options["SchemaDir"]?.GetValue<string>()) ||
                (options["AdminCommands"] != null && Bool(options["AdminCommands"], "AdminCommands"))))
                throw Bad("rehearsal must disable schema writes, journal and admin commands");
            if (gateway && !string.IsNullOrEmpty(scopedRoot))
            {
                var zoneOptions = Obj(Obj(defaults["ZoneServer"], "ZoneServer")["Options"], "ZoneServer.Options");
                string legacyRoot = zoneOptions["RecoveryDirectory"]?.GetValue<string>() ?? "Recovery";
                foreach (string legacy in new[] { Path.GetFullPath(legacyRoot),
                    Path.GetFullPath(legacyRoot, Path.GetDirectoryName(dir)!) }.Distinct(StringComparer.OrdinalIgnoreCase))
                    ScopedRecoveryPaths.VerifyDistinct(legacy, scopedRoot);
                ScopedRecoveryPaths.VerifyScopedInventory(scopedRoot, concurrent && !preview ? scope : null);
                ScopedRecoveryPaths.VerifyGatewayReservation(scope.GatewayRecoveryDirectory(scopedRoot));
                Console.WriteLine($"[Topology] Gateway journal reservation={scope.GatewayRecoveryDirectory(scopedRoot)} (write-behind remains disabled in split mode)");
            }
            if (!gateway && !string.IsNullOrEmpty(scopedRoot))
            {
                string oldRoot = options["RecoveryDirectory"]?.GetValue<string>() ?? "Recovery";
                string target = scope.ChannelRecoveryRoot(scopedRoot);
                ScopedRecoveryPaths.VerifyScopedInventory(scopedRoot, concurrent && !preview ? scope : null);
                // Preview must also reject overlapping or aliased recovery paths.
                {
                    // Never silently hide existing evidence. Check both current and config-parent roots.
                    string[] legacyRoots = { Path.GetFullPath(oldRoot),
                        Path.GetFullPath(oldRoot, Path.GetDirectoryName(dir)!) };
                    foreach (string legacy in legacyRoots.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        ScopedRecoveryPaths.VerifyDistinct(legacy, scopedRoot);
                        ScopedRecoveryPaths.VerifyNoAlias(scope.ZoneRecoveryDirectory(scopedRoot, (uint)serverId));
                        string prior = Path.Combine(legacy, "Zone-" + serverId.ToString(CultureInfo.InvariantCulture));
                        ScopedRecoveryPaths.VerifyLegacyZoneEmpty(prior);
                    }
                }
                options["RecoveryDirectory"] = target;
            }
            Console.WriteLine($"[Topology] recovery scope={scope.RelativeRecoveryRoot}; splitDevelopment={split}; claimDiagnostic={claimDiagnostic}");
            if (preview)
            {
                Console.WriteLine("[Topology] Validation only; no servers started and no secrets resolved.");
                return true;
            }
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [gateway ? "gatewayserver_config.json" : "zoneserver_config.json"] = options.ToJsonString(),
                [role + ".Features.json"] = features.ToJsonString(),
                ["ServerHeartbeat.json"] = hb.ToJsonString()
            };
            if (!gateway && !string.IsNullOrEmpty(scopedRoot))
                ScopedRecoveryPaths.PrepareZoneDirectory(scopedRoot, scope, (uint)serverId, concurrent);
            if (gateway && split && !string.IsNullOrEmpty(scopedRoot))
                ScopedRecoveryPaths.PrepareGatewayDirectory(scopedRoot, scope, concurrent);
            Instance = $"g{groupId:D2}:c{channelId:D2}:{serverId:D2}";
            Scope = scope;
            ConcurrentProcessRehearsalEnabled = concurrent;
            ConcurrentAnchorOwner = concurrent ? anchors[groupId - 1] : Guid.Empty;
            SplitAccountEnabled = split;
            ManagedDatabaseNamesEnabled = managed;
            DockerDevelopmentEnabled = docker;
            GroupClaimDiagnosticEnabled = claimDiagnostic;
            _snapshot = files;
            LoggingSettings = logging;
            EventLoggingSettings = ServerEventLogging.Read(defaults, role);
            argv = controls;
            return true;
        }
        catch (Exception e) when (e is InvalidDataException || e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException || e is ArgumentException || e is FormatException || e is OverflowException)
        {
            // Do not print parser exception text, connection strings or secrets.
            Console.Error.WriteLine(e is InvalidDataException ? e.Message : "[Topology] Configuration rejected: " + e.GetType().Name);
            return false;
        }
    }
}
