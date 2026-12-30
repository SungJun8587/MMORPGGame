using System.Text.Json.Nodes;
using Game.ZoneCommon;

if (args.Length < 1 || args.Length > 2 || (args.Length == 2 && args[1] is not ("account" or "managed" or "managed-account"))) throw new ArgumentException("Provide GameServer Config directory [account|managed|managed-account].");
string source = Path.GetFullPath(args[0]);
string temp = Path.Combine(Path.GetTempPath(), "mmo-topology-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    foreach (string name in new[] { "Infrastructure.json", "ServerTopology.json", "ServerDefaults.json", "ServerSecrets.json" })
        File.Copy(Path.Combine(source, name), Path.Combine(temp, name));
    string top = Path.Combine(temp, "ServerTopology.json");
    string original = File.ReadAllText(top);
    int count = 0;
    void Assert(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
        count++;
    }
    // Separate process mode is needed because the effective runtime snapshot is immutable.
    if (args.Length == 2 && args[1].StartsWith("managed", StringComparison.Ordinal))
    {
        string infraPath = Path.Combine(temp, "Infrastructure.json");
        string defaultsPath = Path.Combine(temp, "ServerDefaults.json");
        var infra = JsonNode.Parse(File.ReadAllText(infraPath))!;
        var defs = JsonNode.Parse(File.ReadAllText(defaultsPath))!;
        var secrets = JsonNode.Parse(File.ReadAllText(Path.Combine(temp,"ServerSecrets.json")))!;
        defs["Development"]!["EnableSplitAccountDatabase"] = true;
        defs["Development"]!["EnableManagedDatabaseNames"] = true;
        defs["Development"]!["EnableGroupClaimDiagnostic"] = false;
        defs["Development"]!["ScopedRecoveryRoot"] = "";
        defs["GatewayServer"]!["Options"]!["RequireAccountAuth"] = true;
        defs["GatewayServer"]!["Options"]!["SchemaDir"] = "";
        defs["GatewayServer"]!["Options"]!["PlayerJournalPath"] = "";
        defs["GatewayServer"]!["Features"]!["Session"]!["SingleAccountSession"] = true;
        defs["GatewayServer"]!["Features"]!["Account"]!["TicketOnly"] = true;
        infra["MySql"]!["AccountDB"]!["Database"] = "account";
        infra["MySql"]!["GameDB01"]!["Database"] = "game01";
        infra["MySql"]!["GameDB02"]!["Database"] = "game02";
        foreach (var item in infra["MySql"]!.AsObject())
        {
            item.Value!["Host"] = "127.0.0.1";
            Environment.SetEnvironmentVariable(item.Value["PasswordEnv"]!.GetValue<string>(), "test-only");
        }
        int i = 0;
        foreach (string key in new[] {"AccountAuthSecretEnv","GatewayKeyEnv","ZoneAuthSecretEnv"})
            Environment.SetEnvironmentVariable(secrets[key]!.GetValue<string>(),new string((char)('a'+i++),32));
        void Save() { File.WriteAllText(infraPath, infra.ToJsonString()); File.WriteAllText(defaultsPath,defs.ToJsonString()); }
        bool ManagedRun(bool preview, bool account = false)
        {
            string[] argv = account ? new[]{"--topology-dir",temp} :
                new[]{"--topology-dir",temp,"--group","1","--channel","1","--gateway","101"};
            if (preview) argv=argv.Append("--validate-topology").ToArray();
            if (account) return TopologyRuntime.TryPrepareAccount(ref argv,out bool accountPreview) && accountPreview==preview;
            return TopologyRuntime.TryPrepare("GatewayServer",ref argv,out bool q) && q==preview;
        }
        Save();
        Assert(ManagedRun(true), "managed topology preview");
        Assert(ManagedRun(true,true), "managed account preview");
        defs["Development"]!["EnableSplitAccountDatabase"]=false; Save();
        Assert(!ManagedRun(true), "managed mode without split rejected");
        defs["Development"]!["EnableSplitAccountDatabase"]=true;
        infra["MySql"]!["GameDB02"]!["Database"]="other"; Save();
        Assert(!ManagedRun(true), "wrong disabled group DB rejected");
        infra["MySql"]!["GameDB02"]!["Database"]="game02";
        infra["MySql"]!["GameDB01"]!["Host"]="192.0.2.1"; Save();
        Assert(!ManagedRun(true), "non-loopback managed target rejected");
        infra["MySql"]!["GameDB01"]!["Host"]="127.0.0.1";
        defs["Development"]!["EnableManagedDatabaseNames"]=false; Save();
        Assert(!ManagedRun(false), "named game DB rejected without explicit opt-in");
        defs["Development"]!["EnableManagedDatabaseNames"]=true; Save();
        var multi=JsonNode.Parse(original)!;
        multi["Groups"]![0]!["Channels"]![1]!["Enabled"]=true;
        File.WriteAllText(top,multi.ToJsonString());
        Assert(!ManagedRun(false), "managed mode does not enable multiple channels");
        File.WriteAllText(top,original);
        Assert(!TopologyRuntime.Enabled,"previews and rejections leave snapshot unchanged");
        bool isAccount=args[1]=="managed-account";
        Assert(ManagedRun(false,isAccount) && TopologyRuntime.ManagedDatabaseNamesEnabled && TopologyRuntime.SplitAccountEnabled,
            "managed runtime configuration snapshot (no DB login)");
        var snapshot=JsonNode.Parse(TopologyRuntime.Read(isAccount?"AccountServer.appsettings.json":"gatewayserver_config.json")!)!;
        string conn=(isAccount?snapshot["Account"]!["GameDB"]:snapshot["GameDB"])!.GetValue<string>();
        var builder=new System.Data.Common.DbConnectionStringBuilder { ConnectionString=conn };
        Assert((string)builder["Database"]==(isAccount?"account":"game01") && (string)builder["SslMode"]=="Required","managed target and TLS");
        Console.WriteLine($"All {count} managed configuration checks passed (offline).");
        return;
    }
    if (args.Length == 2)
    {
        string infraPath = Path.Combine(temp, "Infrastructure.json");
        var infra = JsonNode.Parse(File.ReadAllText(infraPath))!;
        infra["MySql"]!["AccountDB"]!["Database"] = "account_cfg05_dev";
        infra["MySql"]!["GameDB01"]!["Database"] = "game01_cfg05_dev";
        File.WriteAllText(infraPath, infra.ToJsonString());
        string defaultsPath = Path.Combine(temp, "ServerDefaults.json");
        var defs = JsonNode.Parse(File.ReadAllText(defaultsPath))!;
        defs["Development"]!["EnableSplitAccountDatabase"] = true;
        defs["GatewayServer"]!["Options"]!["RequireAccountAuth"] = true;
        defs["GatewayServer"]!["Features"]!["Session"]!["SingleAccountSession"] = true;
        defs["GatewayServer"]!["Features"]!["Account"]!["TicketOnly"] = true;
        File.WriteAllText(defaultsPath, defs.ToJsonString());
        Environment.SetEnvironmentVariable("MMO_ACCOUNT_DB_PASSWORD", "test-only");
        Environment.SetEnvironmentVariable("MMO_ACCOUNT_AUTH_SECRET", new string('a', 32));
        Environment.SetEnvironmentVariable("MMO_GATEWAY_KEY", new string('b', 32));
        string ready = Path.Combine(temp, "ready file.json");
        string stop = Path.Combine(temp, "stop");
        string receipt = Path.Combine(temp, "shutdown.json");
        string[] launch = { "--topology-dir", temp, "--ready-status-file", ready,
            "--shutdown-request-file=" + stop, "--shutdown-status-file", receipt };
        Assert(TopologyRuntime.TryPrepareAccount(ref launch, out bool preview) && !preview &&
            TopologyRuntime.Enabled, "Account runtime snapshot (no database connection)");
        Assert(launch.SequenceEqual(new[] { "--ready-status-file=" + ready, "--shutdown-request-file=" + stop,
            "--shutdown-status-file=" + receipt }), "Account preserves all launch controls");
        Assert(StartupReceipt.TryWrite(ready, "account"), "write new Account readiness receipt");
        var json = JsonNode.Parse(File.ReadAllText(ready))!;
        Assert(json["processId"]!.GetValue<int>() == Environment.ProcessId && json["role"]!.GetValue<string>() == "account",
            "readiness PID/role matches");
        Assert(!StartupReceipt.TryWrite(ready, "account"), "existing readiness receipt not overwritten");
        Console.WriteLine($"All {count} Account launch checks passed.");
        return;
    }
    bool Run(string role, int g, int c, int id, bool preview = true, params string[] extra)
    {
        string[] argv = new[] { "--topology-dir", temp, "--group", g.ToString(), "--channel", c.ToString(),
            role == "GatewayServer" ? "--gateway" : "--zone", id.ToString() }
            .Concat(preview ? new[] { "--validate-topology" } : Array.Empty<string>()).Concat(extra).ToArray();
        return TopologyRuntime.TryPrepare(role, ref argv, out var actual) && actual == preview;
    }
    void Mutate(Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(original)!;
        edit(node);
        File.WriteAllText(top, node.ToJsonString());
    }
    void Restore() => File.WriteAllText(top, original);
    string[] legacy = { "--config=old.json" };
    Assert(TopologyRuntime.TryPrepare("GatewayServer", ref legacy, out bool p) && !p && !TopologyRuntime.Enabled && legacy.Length == 1, "legacy path unchanged");
    Assert(Run("GatewayServer", 1, 1, 101), "gateway preview");
    string readyPath = Path.Combine(temp, "ready path.json");
    Assert(Run("GatewayServer", 1, 1, 101, true, "--ready-status-file", readyPath), "absolute launch control allowed");
    Assert(!Run("GatewayServer", 1, 1, 101, true, "--ready-status-file", "relative.json"), "relative launch control denied");
    Assert(!Run("ZoneServer", 1, 1, 1, true, "--ready-status-file", readyPath, "--shutdown-status-file", readyPath),
        "same file for multiple controls denied");
    Assert(!Run("GatewayServer", 1, 1, 101, true, "--ready-status-file", readyPath, "--ready-status-file", readyPath),
        "duplicate launch control denied");
    var a = new TopologyScope(1, 1, 101);
    var b = new TopologyScope(1, 2, 102);
    var other = new TopologyScope(2, 1, 201);
    Assert(a.GroupAccountKey(42) == b.GroupAccountKey(42), "group account scope shared across channels");
    Assert(a.GroupAccountKey(42) != other.GroupAccountKey(42), "group account scope isolated between groups");
    Assert(a.GatewayLeaseKey != b.GatewayLeaseKey, "channel lease scope isolated");
    Assert(a.TicketScope != b.TicketScope && a.TicketScope != other.TicketScope, "ticket scope differs across groups and channels");
    string defaultPath = Path.Combine(temp, "ServerDefaults.json");
    string originalDefaults = File.ReadAllText(defaultPath);
    string[] patchArgs = { "--topology-dir", temp, "--validate-topology" };
    Assert(!TopologyRuntime.TryPreparePatch(ref patchArgs, out _), "placeholder release denied");
    var patchDefaults = JsonNode.Parse(originalDefaults)!;
    patchDefaults["PatchServer"]!["Patch"]!["Release"] = new string('a', 64);
    File.WriteAllText(defaultPath, patchDefaults.ToJsonString());
    Assert(TopologyRuntime.TryPreparePatch(ref patchArgs, out bool pp) && pp && !TopologyRuntime.Enabled, "patch preview with valid release ID");
    File.WriteAllText(defaultPath, originalDefaults);
    var badDiagnostic = JsonNode.Parse(originalDefaults)!;
    badDiagnostic["Development"]!["EnableGroupClaimDiagnostic"] = true;
    File.WriteAllText(defaultPath, badDiagnostic.ToJsonString());
    Assert(!Run("GatewayServer", 1, 1, 101), "claim diagnostic without split denied");
    File.WriteAllText(defaultPath, originalDefaults);
    var badRecovery = JsonNode.Parse(originalDefaults)!;
    badRecovery["Development"]!["ScopedRecoveryRoot"] = "relative";
    File.WriteAllText(defaultPath, badRecovery.ToJsonString());
    Assert(!Run("ZoneServer", 1, 1, 1), "unsafe recovery root denied");
    File.WriteAllText(defaultPath, originalDefaults);
    Assert(a.ZoneRecoveryDirectory(temp, 1) != b.ZoneRecoveryDirectory(temp, 1), "same Zone1 has distinct scoped path");
    string[] accountArgs = { "--topology-dir", temp, "--validate-topology" };
    Assert(TopologyRuntime.TryPrepareAccount(ref accountArgs, out bool ap) && ap && !TopologyRuntime.Enabled, "AccountServer central preview");
    Assert(Run("ZoneServer", 1, 1, 1), "zone preview");
    Assert(Run("GatewayServer", 1, 2, 102), "disabled channel preview");
    Assert(Run("ZoneServer", 2, 1, 1), "future group preview");
    Assert(!Run("GatewayServer", 1, 2, 102, false), "disabled runtime denied");
    Assert(!Run("GatewayServer", 1, 1, 999), "unknown gateway denied");
    Assert(!Run("GatewayServer", 1, 1, 101, true, "--client-port=7777"), "legacy override denied");
    Mutate(n => n["Groups"]![0]!["Channels"]![1]!["Enabled"] = true);
    Assert(!Run("ZoneServer", 1, 1, 1, false), "multiple active channels denied");
    Restore();
    Mutate(n => n["Groups"]![0]!["Channels"]![1]!["Gateways"]![0]!["ClientPort"] = 7000);
    Assert(!Run("GatewayServer", 1, 1, 101), "duplicate port denied");
    Restore();
    Mutate(n => n["Groups"]![0]!["Channels"]![1]!["Gateways"]![0]!["GatewayId"] = 101);
    Assert(!Run("GatewayServer", 1, 1, 101), "duplicate gateway denied");
    Restore();
    Mutate(n => n["Groups"]![0]!["Channels"]![0]!["Zones"]![0]!["GatewayId"] = 102);
    Assert(!Run("ZoneServer", 1, 1, 1), "cross-channel route denied");
    Restore();
    Mutate(n => n["Groups"]![1]!["GameDB"] = "GameDB01");
    Assert(!Run("GatewayServer", 1, 1, 101), "shared group database denied");
    Restore();
    Mutate(n => n["Groups"]![1]!["Redis"] = "GlobalRedis");
    Assert(!Run("GatewayServer", 1, 1, 101), "global/group Redis target collision denied");
    Restore();
    Mutate(n => n["Groups"]![0]!["Channels"]![0]!["Gateways"]![0]!["ClientBind"] = "0.0.0.0");
    Assert(!Run("GatewayServer", 1, 1, 101, false), "non-loopback runtime denied");
    Restore();
    Assert(!TopologyRuntime.Enabled, "preview and failures do not install snapshot");
    // Last case initializes the process-wide snapshot. No real credentials or connection.
    Environment.SetEnvironmentVariable("MMO_GAME01_DB_PASSWORD", "smoke-test-only");
    Assert(Run("GatewayServer", 1, 1, 101, false), "single dev topology snapshot");
    var options = JsonNode.Parse(TopologyRuntime.Read("gatewayserver_config.json")!)!;
    Assert(options["Port"]!.GetValue<int>() == 7000 && options["ZonePort"]!.GetValue<int>() == 7100,
        "effective routing");
    Assert(TopologyRuntime.Read("zoneserver_config.json") == null, "role isolation");
    Assert(JsonNode.Parse(TopologyRuntime.Read("ServerHeartbeat.json")!)!["RedisConnection"]!.GetValue<string>().StartsWith("127.0.0.1:16379"), "global heartbeat reference");
    Console.WriteLine($"All {count} checks passed.");
}
finally { Directory.Delete(temp, true); }
