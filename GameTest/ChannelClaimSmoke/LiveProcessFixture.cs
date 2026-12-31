using System.Text.Json;
using System.Net.Http.Json;
using Game.GatewayServer;
using Game.Persistence;
using Game.ZoneCommon;
using MySqlConnector;
using StackExchange.Redis;

// Only called by the disposable Compose harness. Never connects to a managed DB.
internal static class LiveProcessFixture
{
    private static async Task VerifyConcurrentLiveAsync(MySqlConnectionStringBuilder settings, CancellationToken ct)
    {
        // Default certificate validation: never bypass TLS or install a certificate.
        using var http = new HttpClient { BaseAddress = new Uri("https://localhost:17443"), Timeout = TimeSpan.FromSeconds(10) };
        var key = Environment.GetEnvironmentVariable("CFG32_PROCESS_GATEWAY");
        if (string.IsNullOrEmpty(key) || key.Length < 32) throw new InvalidOperationException("Fixture Gateway key missing.");
        async Task<JsonElement> Post(string path, RemoteAuthRequest request, bool gateway = false)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(request) };
            if (gateway) message.Headers.Add("X-Gateway-Key", key);
            using var response = await http.SendAsync(message, ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.Clone();
        }
        static void Expect(JsonElement response, AccountResult expected)
        {
            if (response.GetProperty("result").GetInt32() != (int)expected)
                throw new InvalidOperationException("Unexpected fixture authentication result.");
        }
        string name = "cfg" + Guid.NewGuid().ToString("N")[..12];
        string password = Guid.NewGuid().ToString("N");
        var registered = await Post("/auth/register", new(name,password,null,"fixture",1,1));
        Expect(registered, AccountResult.Ok);
        ulong account = registered.GetProperty("accountId").GetUInt64();
        if (account == 0) throw new InvalidOperationException("Fixture Account ID missing.");
        Expect(await Post("/auth/login",new(name,password,null,"fixture",2,2)), AccountResult.InvalidToken);
        Expect(await Post("/auth/login",new(name,password,null,"fixture")), AccountResult.InvalidToken);
        var routes = new[] {(Group:1,Channel:1),(Group:1,Channel:2),(Group:2,Channel:1)};
        foreach (var route in routes)
        {
            var login = await Post("/auth/login",new(name,password,null,"fixture",route.Group,route.Channel));
            Expect(login,AccountResult.Ok);
            if (login.GetProperty("accountId").GetUInt64() != account) throw new InvalidOperationException("Central identity mismatch.");
            string ticket = login.GetProperty("ticket").GetString() ?? "";
            if (ticket.Length != 71) throw new InvalidOperationException("Fixture ticket missing.");
            foreach (var other in routes.Where(r => r != route))
                Expect(await Post("/internal/auth/ticket",new(null,null,ticket,"fixture",other.Group,other.Channel),true),AccountResult.InvalidToken);
            var accepted = await Post("/internal/auth/ticket",new(null,null,ticket,"fixture",route.Group,route.Channel),true);
            Expect(accepted,AccountResult.Ok);
            if (accepted.GetProperty("accountId").GetUInt64() != account) throw new InvalidOperationException("Ticket account mismatch.");
            Expect(await Post("/internal/auth/ticket",new(null,null,ticket,"fixture",route.Group,route.Channel),true),AccountResult.InvalidToken);
        }
        using var redis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:26379,abortConnect=true,connectTimeout=3000");
        foreach (int group in new[] {1,2})
        {
            settings.Database = $"cfg32_process_g{group}_cfg05_dev";
            await using var connection = new MySqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"SELECT COUNT(*) FROM gateway_channel_startup_guard c
                JOIN gateway_startup_guard a ON a.id=1 AND a.owner_id=c.owner_id
                JOIN gateway_recovery_producer_scope s ON s.group_id=c.group_id AND s.channel_id=c.channel_id AND s.gateway_id=c.gateway_id
                JOIN producer_identity p ON p.server_id=s.server_id
                JOIN gateway_diagnostic_run d ON d.server_id=p.server_id AND d.instance_epoch=p.instance_epoch AND d.instance_id=p.instance_id
                AND d.group_id=c.group_id AND d.channel_id=c.channel_id AND d.gateway_id=c.gateway_id";
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) != (group == 1 ? 2 : 1))
                throw new InvalidOperationException("Live SQL anchor/channel/producer inventory mismatch.");
            foreach (var route in routes.Where(r => r.Group == group))
                if (!await redis.GetDatabase(group).KeyExistsAsync($"mmorpg:world:{group}:gateway:{group*100+route.Channel}:lease"))
                    throw new InvalidOperationException("Live group Redis lease missing.");
        }
        var heartbeatKeys = new List<string> { "server:account:01" };
        foreach (var route in routes)
        {
            heartbeatKeys.Add($"server:gateway:g{route.Group:D2}:c{route.Channel:D2}:{route.Group*100+route.Channel:D2}");
            heartbeatKeys.Add($"server:zone:g{route.Group:D2}:c{route.Channel:D2}:01");
        }
        var globalRedis = redis.GetDatabase(0);
        bool allHeartbeats = false;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            var active = await globalRedis.KeyExistsAsync(heartbeatKeys.Select(x => (RedisKey)x).ToArray());
            if (active == heartbeatKeys.Count) { allHeartbeats = true; break; }
            await Task.Delay(1000,ct);
        }
        if (!allHeartbeats) throw new InvalidOperationException("Seven distinct global heartbeat keys required.");
        Console.WriteLine("[CONCURRENT LIVE PASS] Central identity, exact-route ticket issuance/consumption, wrong-route and replay rejection, SQL and Redis writer scopes.");
    }

    internal static async Task RunAsync(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("CFG12_TEST_MYSQL") ?? throw new InvalidOperationException("Fixture connection required.");
        var settings = new MySqlConnectionStringBuilder(cs);
        if (settings.Server != "127.0.0.1" || settings.Port != 23306 || settings.UserID != "recovery_test")
            throw new InvalidOperationException("Dedicated loopback fixture required.");
        int group = settings.Database switch
        {
            "cfg32_process_account_cfg05_dev" => 0,
            "cfg32_process_g1_cfg05_dev" => 1,
            "cfg32_process_g2_cfg05_dev" => 2,
            _ => throw new InvalidOperationException("Dedicated process fixture database required.")
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        if (args.Length == 1 && args[0] == "--process-live-check" && group != 0)
        {
            await VerifyConcurrentLiveAsync(settings, ct);
            return;
        }
        await using var db = new MySqlConnection(cs);
        await db.OpenAsync(ct);
        async Task<long> Scalar(string sql)
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        if (args.Length == 1 && args[0] == "--process-init")
        {
            if (await Scalar("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE()") != 0)
                throw new InvalidOperationException("Process fixture must be empty.");
            string kind = group == 0 ? "Account" : "Game";
            string? schema = null;
            for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
            {
                var candidate = Path.Combine(dir,"DatabaseMigrator","Schema",kind);
                if (Directory.Exists(candidate)) { schema = candidate; break; }
            }
            if (schema == null) throw new DirectoryNotFoundException("Fixture schema missing.");
            int expected = group == 0 ? 1 : 44;
            // The managed manifest applies only 001 to the AccountDB. Some source
            // trees still retain optional 002 tickets; Redis tickets are used here.
            string? isolatedAccountSchema = null;
            try
            {
                if (group == 0)
                {
                    isolatedAccountSchema = Path.Combine(Path.GetTempPath(),"cfg32-account-schema-"+Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(isolatedAccountSchema);
                    File.Copy(Path.Combine(schema,"001_account_identity.sql"),Path.Combine(isolatedAccountSchema,"001_account_identity.sql"));
                    schema = isolatedAccountSchema;
                }
                if (Directory.GetFiles(schema,"*.sql").Length != expected) throw new InvalidOperationException("Unexpected fixture migration count.");
                using var admin = new Core.Data.MySqlDb(settings.ConnectionString,null,
                    new Core.Data.DbMetrics(new Core.Util.MetricRegistry(),0,null,"process_test"));
                if (await Core.Data.MigrationRunner.MigrateAsync(admin,schema,ct) != expected)
                    throw new InvalidOperationException("Unexpected fixture migration result.");
            }
            finally
            {
                if (isolatedAccountSchema != null && Directory.Exists(isolatedAccountSchema))
                    Directory.Delete(isolatedAccountSchema,true);
            }
            if (group != 0)
            {
                for (int channel = 1; channel <= (group == 1 ? 2 : 1); channel++)
                {
                    await using var tx = await db.BeginTransactionAsync(ct);
                    await using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.Parameters.AddWithValue("@s",Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("@i",Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("@g",group);
                    cmd.Parameters.AddWithValue("@c",channel);
                    cmd.Parameters.AddWithValue("@w",group*100+channel);
                    cmd.CommandText = "INSERT INTO producer_identity(server_id,instance_epoch,instance_id) VALUES(@s,1,@i)";
                    if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Fixture producer insert failed.");
                    cmd.CommandText = "INSERT INTO gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id) VALUES(@s,@g,@c,@w)";
                    if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Fixture mapping insert failed.");
                    await tx.CommitAsync(ct);
                }
            }
            Console.WriteLine($"[PROCESS FIXTURE INIT] group={group}; schema={expected}");
            return;
        }
        if (args.Length == 1 && args[0] == "--process-anchor" && group != 0)
        {
            if (await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard") != 0 ||
                !StartupRecoveryGuard.TryVerify(cs, true) || !GatewayStartupGuard.TryClaim(cs, out Guid anchor))
                throw new InvalidOperationException("Fixture anchor acquisition failed.");
            Console.WriteLine("CFG32_ANCHOR=" + anchor.ToString("N"));
            return;
        }
        bool concurrent = args.Length > 0 && args[0] == "--process-rotate-concurrent";
        if (args.Length != 4 || (!concurrent && args[0] != "--process-rotate") || group == 0 ||
            !int.TryParse(args[1],out int cid) || cid < 1 || cid > (group == 1 ? 2 : 1) ||
            !ulong.TryParse(args[2],out ulong epoch) || (concurrent ? epoch is not (3 or 4) : epoch is not (1 or 2)))
            throw new InvalidOperationException("Invalid process rotation fixture arguments.");
        var scope = new TopologyScope(group,cid,group*100+cid);
        string resultPath = Path.GetFullPath(args[3]);
        if (Path.GetFileName(resultPath) != "rehearsal.completed.json" ||
            File.Exists(Path.Combine(Path.GetDirectoryName(resultPath)!,"ProcessRuns","active.json")))
            throw new InvalidOperationException("Incomplete supervisor lifecycle.");
        using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
        var node = result.RootElement;
        if (node.GetProperty("SchemaVersion").GetInt32() != (concurrent ? 2 : 1))
            throw new InvalidOperationException("Unexpected receipt schema.");
        if (concurrent)
        {
            ScopedRecoveryPaths.VerifyScopedInventory(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(resultPath)!)!, "ScopedRecovery"));
            if (!node.GetProperty("LiveChecksPassed").GetBoolean())
                throw new InvalidOperationException("Live route checks missing.");
            var ready = Path.Combine(node.GetProperty("RunDir").GetString()!, "stack.ready.json");
            using var readyDoc = JsonDocument.Parse(File.ReadAllText(ready));
            var children = readyDoc.RootElement.GetProperty("Children").EnumerateArray().ToArray();
            var expectedKeys = new[] {"account","g1-c1-gw101","g1-c1-zone1","g1-c2-gw102","g1-c2-zone1","g2-c1-gw201","g2-c1-zone1"};
            if (children.Length != 7 || children.Select(c => c.GetProperty("Pid").GetInt32()).Distinct().Count() != 7 ||
                !children.Select(c => c.GetProperty("Key").GetString()).ToHashSet().SetEquals(expectedKeys))
                throw new InvalidOperationException("Concurrent stack readiness incomplete.");
            var routes = node.GetProperty("Gateways").EnumerateArray().ToArray();
            if (routes.Length != 3 || !routes.Select(r => r.GetProperty("Gateway").GetInt32()).ToHashSet().SetEquals(new[] {101,102,201}))
                throw new InvalidOperationException("Concurrent gateway inventory incomplete.");
            node = routes.Single(r => r.GetProperty("Gateway").GetInt32() == scope.GatewayId);
        }
        if (
            node.GetProperty("Group").GetInt32() != group ||
            node.GetProperty("Channel").GetInt32() != cid ||
            node.GetProperty("Gateway").GetInt32() != scope.GatewayId ||
            !Guid.TryParseExact(node.GetProperty("GuardOwner").GetString(),"N",out Guid owner) || owner == Guid.Empty)
            throw new InvalidOperationException("Rehearsal receipt scope mismatch.");
        // The PowerShell runner checked every owned process exited, and holds
        // exclusive use of this disposable Compose fixture. No managed authorization.
        using var redis = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:26379,abortConnect=true,connectTimeout=3000");
        var redisDb = redis.GetDatabase(group);
        if ((long)await redisDb.ExecuteAsync("DBSIZE") != 0)
            throw new InvalidOperationException("Fixture group Redis must be empty before rotation.");
        ProducerIdentity previous;
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = @"SELECT p.server_id,p.instance_epoch,p.instance_id
                FROM producer_identity p JOIN gateway_recovery_producer_scope s ON s.server_id=p.server_id
                WHERE s.group_id=@g AND s.channel_id=@c AND s.gateway_id=@w";
            cmd.Parameters.AddWithValue("@g",group);cmd.Parameters.AddWithValue("@c",cid);cmd.Parameters.AddWithValue("@w",scope.GatewayId);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct) || rd.GetFieldValue<ulong>(1) != epoch) throw new InvalidOperationException("Expected fixture producer epoch absent.");
            previous = new ProducerIdentity(Guid.ParseExact(rd.GetString(0),"N"),epoch,Guid.ParseExact(rd.GetString(2),"N"));
            if (await rd.ReadAsync(ct)) throw new InvalidOperationException("Ambiguous fixture producer.");
        }
        long expectedBefore = concurrent ? (group == 1 ? 3 - cid : 1) : 1;
        if (await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard") != expectedBefore)
            throw new InvalidOperationException("Unexpected channel guard count before rotation.");
        if (concurrent && GatewayChannelStartupGuard.TryClaim(cs,scope,owner,true))
            throw new InvalidOperationException("Duplicate channel guard unexpectedly acquired.");
        if (concurrent && (GatewayChannelStartupGuard.TryClaim(cs,scope,Guid.NewGuid(),true) ||
            GatewayChannelStartupGuard.TryClaim(cs,new TopologyScope(group == 1 ? 2 : 1,1,group == 1 ? 201 : 101),owner,true) ||
            GatewayChannelStartupGuard.TryClaim(cs,scope,owner,false)))
            throw new InvalidOperationException("Invalid or legacy channel claim unexpectedly acquired.");
        if (concurrent && GatewayStartupGuard.TryClaim(cs, out _))
            throw new InvalidOperationException("Legacy DB-wide guard unexpectedly acquired.");
        var registry = new DurableRecoveryRegistry(cs,scope,owner,concurrent);
        if (!await registry.IsCurrentAsync(previous,ct)) throw new InvalidOperationException("Completed process receipt does not match bound producer.");
        var next = await registry.RotateDiagnosticFixtureAsync(previous,Guid.NewGuid(),ct);
        if (next == null || next.InstanceEpoch != epoch+1 ||
            await registry.IsCurrentAsync(previous,ct) ||
            await Scalar("SELECT COUNT(*) FROM gateway_startup_guard") != (expectedBefore > 1 ? 1 : 0) ||
            await Scalar("SELECT COUNT(*) FROM gateway_channel_startup_guard") != expectedBefore - 1)
            throw new InvalidOperationException("Fixture rotation or old epoch fence failed.");
        Console.WriteLine($"[PROCESS RESTART PASS] g{group}/c{cid}/gw{scope.GatewayId}: epoch {epoch} -> {next.InstanceEpoch}; real server receipts verified; diagnostic only");
    }
}
