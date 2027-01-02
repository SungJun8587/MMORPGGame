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
        infra["MySql"]!["GlobalDB"]!["Database"] = "GlobalDB";
        infra["MySql"]!["GameDB01"]!["Database"] = "GameDB01";
        infra["MySql"]!["GameDB02"]!["Database"] = "GameDB02";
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
        infra["MySql"]!["GameDB02"]!["Database"]="GameDB02";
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
        Assert((string)builder["Database"]==(isAccount?"GlobalDB":"GameDB01") && (string)builder["SslMode"]=="Required","managed target and TLS");
        Console.WriteLine($"All {count} managed configuration checks passed (offline).");
        return;
    }
    if (args.Length == 2)
    {
        string infraPath = Path.Combine(temp, "Infrastructure.json");
        var infra = JsonNode.Parse(File.ReadAllText(infraPath))!;
        infra["MySql"]!["GlobalDB"]!["Database"] = "account_cfg05_dev";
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
    // Each diagnostic case explicitly sets its prerequisites. Managed names
    // require split mode, so disable them to isolate the diagnostic guard.
    try
    {
        foreach (bool split in new[] { false, true })
        foreach (bool diagnostic in new[] { false, true })
        {
            var fixture = JsonNode.Parse(originalDefaults)!;
            fixture["Development"]!["EnableSplitAccountDatabase"] = split;
            fixture["Development"]!["EnableManagedDatabaseNames"] = false;
            fixture["Development"]!["EnableGroupClaimDiagnostic"] = diagnostic;
            fixture["Development"]!["ScopedRecoveryRoot"] = "";
            File.WriteAllText(defaultPath, fixture.ToJsonString());
            bool expected = split || !diagnostic;
            Assert(Run("GatewayServer", 1, 1, 101) == expected,
                $"claim diagnostic preview: split={split}, diagnostic={diagnostic}");
            string[] diagnosticAccountArgs = { "--topology-dir", temp, "--validate-topology" };
            bool accepted = TopologyRuntime.TryPrepareAccount(ref diagnosticAccountArgs, out bool diagnosticPreview);
            Assert(accepted == expected && (!accepted || diagnosticPreview),
                $"account diagnostic preview: split={split}, diagnostic={diagnostic}");
        }
        Assert(!TopologyRuntime.Enabled, "diagnostic previews leave snapshot unchanged");
    }
    finally { File.WriteAllText(defaultPath, originalDefaults); }
    // The new rehearsal flag alone must never unlock the configured managed DB.
    var unsafeRehearsal = JsonNode.Parse(originalDefaults)!;
    unsafeRehearsal["Development"]!["EnableProcessRehearsal"] = true;
    unsafeRehearsal["Development"]!["EnableGroupClaimDiagnostic"] = true;
    unsafeRehearsal["Development"]!["EnableSplitAccountDatabase"] = true;
    unsafeRehearsal["Development"]!["EnableManagedDatabaseNames"] = true;
    File.WriteAllText(defaultPath, unsafeRehearsal.ToJsonString());
    Assert(!Run("GatewayServer",1,1,101), "managed topology cannot enable process rehearsal");
    unsafeRehearsal["Development"]!["EnableManagedDatabaseNames"] = false;
    unsafeRehearsal["Development"]!["ScopedRecoveryRoot"] = Path.Combine(Path.GetDirectoryName(temp)!,"ScopedRecovery");
    File.WriteAllText(defaultPath,unsafeRehearsal.ToJsonString());
    Assert(!Run("GatewayServer",1,1,101), "normal database endpoints cannot enable process rehearsal");
    File.WriteAllText(defaultPath, originalDefaults);
    var unsafeConcurrent = JsonNode.Parse(originalDefaults)!;
    unsafeConcurrent["Development"]!["EnableConcurrentProcessRehearsal"] = true;
    unsafeConcurrent["Development"]!["EnableProcessRehearsal"] = false;
    File.WriteAllText(defaultPath, unsafeConcurrent.ToJsonString());
    Assert(!Run("GatewayServer",1,1,101), "concurrent flag without fixture denied");
    string[] concurrentAccountArgs = { "--topology-dir", temp, "--validate-topology" };
    Assert(!TopologyRuntime.TryPrepareAccount(ref concurrentAccountArgs, out _), "account concurrent flag without fixture denied");
    File.WriteAllText(defaultPath, originalDefaults);
    var badRecovery = JsonNode.Parse(originalDefaults)!;
    badRecovery["Development"]!["ScopedRecoveryRoot"] = "relative";
    File.WriteAllText(defaultPath, badRecovery.ToJsonString());
    Assert(!Run("ZoneServer", 1, 1, 1), "unsafe recovery root denied");
    File.WriteAllText(defaultPath, originalDefaults);
    Assert(a.ZoneRecoveryDirectory(temp, 1) != b.ZoneRecoveryDirectory(temp, 1), "same Zone1 has distinct scoped path");
    string evidence = Path.Combine(temp, "legacy-evidence-test");
    Directory.CreateDirectory(evidence);
    bool LegacyDenied()
    {
        try { ScopedRecoveryPaths.VerifyLegacyZoneEmpty(evidence); return false; }
        catch (InvalidOperationException) { return true; }
        catch (IOException) { return true; }
    }
    Assert(!LegacyDenied(), "empty legacy recovery allowed");
    foreach (string name in new[] { "pending.HOLD", "partial.tmp", "unknown.bin" })
    {
        string file = Path.Combine(evidence, name);
        File.WriteAllText(file, "fixture");
        Assert(LegacyDenied(), "legacy evidence denied: " + name);
        File.Delete(file);
    }
    File.WriteAllText(Path.Combine(evidence, "done.resolved"), "fixture");
    Assert(!LegacyDenied(), "resolved legacy evidence allowed");
    Directory.CreateDirectory(Path.Combine(evidence, "unexpected"));
    Assert(LegacyDenied(), "unexpected legacy directory denied");
    Directory.Delete(Path.Combine(evidence, "unexpected"));
    using (var held = new FileStream(Path.Combine(evidence, "recovery.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        Assert(LegacyDenied(), "busy legacy recovery lock denied");
    Assert(!LegacyDenied(), "released legacy recovery lock allowed");
    string inventory = Path.Combine(temp, "scoped-inventory");
    string priorZone = b.ZoneRecoveryDirectory(inventory, 1);
    Directory.CreateDirectory(priorZone);
    bool InventoryDenied()
    {
        try { ScopedRecoveryPaths.VerifyScopedInventory(inventory); return false; }
        catch (InvalidOperationException) { return true; }
        catch (IOException) { return true; }
    }
    Assert(!InventoryDenied(), "empty prior channel inventory allowed");
    string priorHold = Path.Combine(priorZone, "pending.hold");
    File.WriteAllText(priorHold, "fixture");
    Assert(InventoryDenied(), "prior channel pending evidence blocks inventory");
    File.Delete(priorHold);
    File.WriteAllText(Path.Combine(priorZone, "done.resolved"), "fixture");
    Assert(!InventoryDenied(), "resolved prior channel evidence allowed");
    string unknown = Path.Combine(inventory, "unknown.bin");
    File.WriteAllText(unknown, "fixture");
    Assert(InventoryDenied(), "unknown scoped root entry denied");
    File.Delete(unknown);
    using (var held = new FileStream(Path.Combine(priorZone, "recovery.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
    {
        Assert(InventoryDenied(), "prior channel busy lock denied");
        ScopedRecoveryPaths.VerifyScopedInventory(inventory, a);
        Assert(true, "concurrent fixture tolerates only known peer lock");
        bool ownDenied = false;
        try { ScopedRecoveryPaths.VerifyScopedInventory(inventory, b); }
        catch (IOException) { ownDenied = true; }
        Assert(ownDenied, "concurrent fixture rejects own busy lock");
        File.WriteAllText(priorHold,"fixture");
        bool peerEvidenceDenied = false;
        try { ScopedRecoveryPaths.VerifyScopedInventory(inventory,a); }
        catch (InvalidOperationException) { peerEvidenceDenied = true; }
        Assert(peerEvidenceDenied,"concurrent fixture rejects peer pending evidence");
        File.Delete(priorHold);
    }
    Assert(!InventoryDenied(), "prior channel released lock allowed");

    string prepared = Path.Combine(temp, "prepared-recovery");
    ScopedRecoveryPaths.PrepareZoneDirectory(prepared, a, 1);
    ScopedRecoveryPaths.PrepareZoneDirectory(prepared, b, 1);
    ScopedRecoveryPaths.PrepareZoneDirectory(prepared, other, 1);
    Assert(Directory.Exists(a.ZoneRecoveryDirectory(prepared, 1)), "g1/c1 recovery prepared");
    Assert(Directory.Exists(b.ZoneRecoveryDirectory(prepared, 1)), "g1/c2 recovery prepared");
    Assert(Directory.Exists(other.ZoneRecoveryDirectory(prepared, 1)), "g2/c1 recovery prepared");
    ScopedRecoveryPaths.PrepareZoneDirectory(prepared, a, 1);
    Assert(Directory.GetFileSystemEntries(a.ZoneRecoveryDirectory(prepared, 1)).Length == 0, "repeat preparation preserves empty directory");
    foreach (var route in new[] { a, b, other })
    {
        ScopedRecoveryPaths.PrepareGatewayDirectory(prepared, route);
        Assert(Directory.Exists(route.GatewayRecoveryDirectory(prepared)), "Gateway reservation prepared: " + route.RelativeRecoveryRoot);
    }
    Assert(a.GatewayRecoveryDirectory(prepared) != b.GatewayRecoveryDirectory(prepared) &&
        a.GatewayRecoveryDirectory(prepared) != other.GatewayRecoveryDirectory(prepared), "Gateway reservation isolated");
    string gatewayEvidence = Path.Combine(b.GatewayRecoveryDirectory(prepared), "pending.journal");
    File.WriteAllText(gatewayEvidence, "fixture");
    bool gatewayDenied = false;
    try { ScopedRecoveryPaths.PrepareGatewayDirectory(prepared, a); }
    catch (InvalidOperationException) { gatewayDenied = true; }
    Assert(gatewayDenied && File.Exists(gatewayEvidence), "prior Gateway journal blocks new reservation without deletion");
    File.Delete(gatewayEvidence);
    string noncanonical = Path.Combine(prepared, "Group-001");
    Directory.CreateDirectory(noncanonical);
    bool denied = false;
    try { ScopedRecoveryPaths.PrepareZoneDirectory(prepared, a, 2); }
    catch (InvalidOperationException) { denied = true; }
    Assert(denied && !Directory.Exists(a.ZoneRecoveryDirectory(prepared, 2)), "noncanonical group blocks preparation");
    Directory.Delete(noncanonical);
    string blocker = Path.Combine(b.ZoneRecoveryDirectory(prepared, 1), "pending.hold");
    File.WriteAllText(blocker, "fixture");
    denied = false;
    try { ScopedRecoveryPaths.PrepareZoneDirectory(prepared, a, 2); }
    catch (InvalidOperationException) { denied = true; }
    Assert(denied && File.Exists(blocker) && !Directory.Exists(a.ZoneRecoveryDirectory(prepared, 2)), "prior channel evidence blocks preparation without deletion");
    File.Delete(blocker);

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
    var snapshotInfra = JsonNode.Parse(File.ReadAllText(Path.Combine(temp, "Infrastructure.json")))!;
    foreach (var item in snapshotInfra["MySql"]!.AsObject())
        Environment.SetEnvironmentVariable(item.Value!["PasswordEnv"]!.GetValue<string>(), "smoke-test-only");
    foreach (var item in snapshotInfra["Redis"]!.AsObject())
        if (item.Value!["PasswordEnv"] is JsonNode passwordEnv)
            Environment.SetEnvironmentVariable(passwordEnv.GetValue<string>(), "smoke-test-only");
    var snapshotSecrets = JsonNode.Parse(File.ReadAllText(Path.Combine(temp, "ServerSecrets.json")))!;
    int secretIndex = 0;
    foreach (string key in new[] { "AccountAuthSecretEnv", "GatewayKeyEnv", "ZoneAuthSecretEnv" })
        Environment.SetEnvironmentVariable(snapshotSecrets[key]!.GetValue<string>(), new string((char)('a' + secretIndex++), 32));
    Assert(Run("GatewayServer", 1, 1, 101, false), "single dev topology snapshot");
    var options = JsonNode.Parse(TopologyRuntime.Read("gatewayserver_config.json")!)!;
    Assert(options["Port"]!.GetValue<int>() == 7000 && options["ZonePort"]!.GetValue<int>() == 7100,
        "effective routing");
    Assert(TopologyRuntime.Read("zoneserver_config.json") == null, "role isolation");
    Assert(JsonNode.Parse(TopologyRuntime.Read("ServerHeartbeat.json")!)!["RedisConnection"]!.GetValue<string>().StartsWith("127.0.0.1:16379"), "global heartbeat reference");
    Console.WriteLine($"All {count} checks passed.");
}
finally { Directory.Delete(temp, true); }
