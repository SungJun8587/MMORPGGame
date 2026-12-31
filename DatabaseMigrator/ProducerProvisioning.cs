using System.Data;
using System.Text.Json.Nodes;
using MySqlConnector;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Game.ProducerProvisioningSmoke")]

internal sealed record ProducerRoute(int Group,int Channel,int Gateway);
internal sealed record ProducerTarget(Store Store,ProducerRoute[] Routes)
{
    internal static ProducerTarget Load(Plan plan,string config,int groupId)
    {
        static ProvisioningDiagnosticException Invalid()=>new("PRODUCER-TOPOLOGY","Invalid or ambiguous group/channel/gateway routing.");
        static int Positive(JsonNode? n)=>n is JsonValue v&&v.TryGetValue<int>(out int id)&&id>0?id:throw Invalid();
        static JsonArray Array(JsonNode? n)=>n as JsonArray??throw Invalid();
        var top=JsonNode.Parse(File.ReadAllText(Path.Combine(config,"ServerTopology.json")));
        var defaults=JsonNode.Parse(File.ReadAllText(Path.Combine(config,"ServerDefaults.json")));
        if(defaults?["Development"]?["EnableGroupClaimDiagnostic"]?.GetValue<bool>()!=false)
            throw new ProvisioningDiagnosticException("PRODUCER-DIAGNOSTIC","Disable group claim diagnostic before provisioning or verification.");
        var groups=new HashSet<int>();
        var gateways=new HashSet<int>();
        ProducerTarget? target=null;
        foreach(var g in Array(top?["Groups"]))
        {
            int group=Positive(g?["GroupId"]);
            if(!groups.Add(group))throw Invalid();
            var channels=new HashSet<int>();
            var routes=new List<ProducerRoute>();
            foreach(var c in Array(g?["Channels"]))
            {
                int channel=Positive(c?["ChannelId"]);
                if(!channels.Add(channel))throw Invalid();
                var gw=Array(c?["Gateways"]);
                if(gw.Count!=1)throw Invalid(); // existing dedicated channel topology
                int gateway=Positive(gw[0]?["GatewayId"]);
                if(!gateways.Add(gateway))throw Invalid();
                routes.Add(new(group,channel,gateway));
            }
            if(routes.Count is <1 or >4096)throw Invalid();
            if(group==groupId)
            {
                var store=plan.Stores.SingleOrDefault(s=>!s.Account&&s.Ref==g?["GameDB"]?.GetValue<string>())??throw Invalid();
                target=new(store,routes.OrderBy(r=>r.Channel).ToArray());
            }
        }
        return target??throw Invalid();
    }
    internal void Print()
    {
        foreach(var r in Routes)Console.WriteLine($"[PRODUCER PLAN] {Store.Ref}: group={r.Group} channel={r.Channel} gateway={r.Gateway}");
    }
}

internal static class ProducerRegistration
{
    private static ProvisioningDiagnosticException Fail(string code,string message)=>new(code,message);
    // Conservative bootstrap: do not guess a mapping for any historic producer.
    private static readonly string[] HistoryTables={
        "gateway_recovery","gateway_diagnostic_run","player_ownership_producer","player_final_receipt_producer",
        "gateway_account_character_intent","gateway_zone_account_intent","gateway_zone_account_owner","gateway_entry_attempt"
    };
    private static readonly string[] QuietTables={"gateway_channel_startup_guard","world_account_session","player_journal_receipt"};
    private static bool CanonicalId(string id)=>Guid.TryParseExact(id,"N",out var g)&&g!=Guid.Empty&&id==g.ToString("N");
    internal static async Task RunAsync(MySqlConnection c,ProducerRoute[] routes,bool apply,CancellationToken ct)
    {
        if(routes.Length==0 || routes.Any(r=>r.Group<=0||r.Channel<=0||r.Gateway<=0) ||
            routes.Select(r=>r.Group).Distinct().Count()!=1 || routes.Select(r=>r.Channel).Distinct().Count()!=routes.Length ||
            routes.Select(r=>r.Gateway).Distinct().Count()!=routes.Length)
            throw Fail("PRODUCER-ROUTES","Expected one group with unique channels and gateways.");
        await using var tx=await c.BeginTransactionAsync(apply ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead,ct);
        async Task<object?> Scalar(string sql,params (string,object)[] args)
        {
            await using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;cmd.CommandTimeout=10;
            foreach(var (k,v) in args)cmd.Parameters.AddWithValue(k,v);
            return await cmd.ExecuteScalarAsync(ct);
        }
        async Task<int> Exec(string sql,params (string,object)[] args)
        {
            await using var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;cmd.CommandTimeout=10;
            foreach(var (k,v) in args)cmd.Parameters.AddWithValue(k,v);
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        async Task<long> Count(string sql,params (string,object)[] args)=>Convert.ToInt64(await Scalar(sql,args));
        async Task Empty(string table)
        {
            if(await Count("SELECT COUNT(*) FROM "+Plan.Q(table))!=0)
                throw Fail("PRODUCER-INVENTORY",table+": nonempty; manual provenance review required.");
        }
        async Task Unique(string table,string index,string columns)
        {
            var value=Convert.ToString(await Scalar(@"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ',')
                FROM information_schema.STATISTICS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@t AND INDEX_NAME=@i AND NON_UNIQUE=0 AND SUB_PART IS NULL",("@t",table),("@i",index)));
            if(value!=columns)throw Fail("PRODUCER-SCHEMA",table+": required unique index missing or changed.");
        }
        foreach(string table in HistoryTables.Concat(QuietTables).Concat(new[]{"gateway_startup_guard","producer_identity","gateway_recovery_producer_scope","player_ownership","player_save_version","players"}))
        {
            if(await Count(@"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@t AND ENGINE='InnoDB' AND TABLE_TYPE='BASE TABLE'",("@t",table))!=1)
                throw Fail("PRODUCER-SCHEMA",table+": expected InnoDB base table.");
        }
        if(await Count(@"SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_SCHEMA=DATABASE()
            AND EVENT_OBJECT_TABLE IN ('gateway_startup_guard','producer_identity','gateway_recovery_producer_scope')")!=0)
            throw Fail("PRODUCER-SCHEMA","Unexpected triggers on producer registration tables.");
        await Unique("gateway_startup_guard","PRIMARY","id");
        await Unique("producer_identity","PRIMARY","server_id");
        await Unique("producer_identity","uq_producer_instance","instance_id");
        await Unique("gateway_recovery_producer_scope","PRIMARY","server_id");
        await Unique("gateway_recovery_producer_scope","uq_gateway_recovery_scope","group_id,channel_id,gateway_id");
        await Empty("gateway_startup_guard");
        string temporaryOwner=Guid.NewGuid().ToString("N");
        if(apply)
        {
            // Transaction-local sentinel: competing managed Gateway startup INSERT
            // cannot acquire id=1 until this transaction completes. No existing
            // guard is ever released; non-cooperating writers need external fencing.
            try
            {
                if(await Exec("INSERT INTO gateway_startup_guard(id,owner_id,claimed_at) VALUES(1,@o,UTC_TIMESTAMP(6))",("@o",temporaryOwner))!=1)
                    throw Fail("PRODUCER-GUARD","Could not reserve startup slot.");
            }
            catch(MySqlException e) when(e.Number==1062)
            {throw Fail("PRODUCER-GUARD","Existing gateway guard; registration denied.");}
        }
        if(apply && await Count("SELECT COUNT(*) FROM gateway_startup_guard")!=1)
            throw Fail("PRODUCER-GUARD","Unexpected additional startup guard.");
        foreach(var table in QuietTables)await Empty(table);
        if(await Count("SELECT COUNT(*) FROM player_ownership WHERE phase<>0")!=0 ||
           await Count(@"SELECT COUNT(*) FROM player_ownership o LEFT JOIN player_save_version v ON v.char_id=o.char_id
                LEFT JOIN players p ON p.char_id=o.char_id WHERE v.char_id IS NULL OR p.char_id IS NULL OR v.ownership_epoch<>o.ownership_epoch")!=0)
            throw Fail("PRODUCER-OWNERSHIP","Unreleased or inconsistent ownership.");
        // Both new registration and verification of an unused initial registration
        // intentionally reject historical provenance; there is no automatic rotation.
        foreach(var table in HistoryTables)await Empty(table);
        long ids=await Count("SELECT COUNT(*) FROM producer_identity");
        long mappings=await Count("SELECT COUNT(*) FROM gateway_recovery_producer_scope");
        bool fresh=ids==0&&mappings==0;
        if(fresh && !apply)throw Fail("PRODUCER-MISSING","No producer registration; run the explicit provisioning plan and apply.");
        if(!fresh && (ids!=routes.Length || mappings!=routes.Length))
            throw Fail("PRODUCER-PARTIAL","Partial, foreign or orphan registration; no changes allowed.");
        if(fresh)
        {
            foreach(var r in routes)
            {
                string server=Guid.NewGuid().ToString("N"),instance=Guid.NewGuid().ToString("N");
                if(await Exec("INSERT INTO producer_identity(server_id,instance_epoch,instance_id) VALUES(@s,1,@i)",("@s",server),("@i",instance))!=1 ||
                   await Exec(@"INSERT INTO gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id)
                        VALUES(@s,@g,@c,@w)",("@s",server),("@g",r.Group),("@c",r.Channel),("@w",r.Gateway))!=1)
                    throw Fail("PRODUCER-INSERT","Unexpected insert result; transaction not committed.");
            }
        }
        // Exact scope and identity validation before commit, also used for read-only verification.
        var expected=routes.ToHashSet();
        var seenInstances=new HashSet<string>(StringComparer.Ordinal);
        await using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandTimeout=10;
            cmd.CommandText=@"SELECT s.group_id,s.channel_id,s.gateway_id,s.server_id,p.instance_epoch,p.instance_id
                FROM gateway_recovery_producer_scope s LEFT JOIN producer_identity p ON p.server_id=s.server_id";
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))
            {
                var route=new ProducerRoute(checked((int)rd.GetUInt32(0)),checked((int)rd.GetUInt32(1)),checked((int)rd.GetUInt32(2)));
                if(!expected.Remove(route)||!CanonicalId(rd.GetString(3))||rd.IsDBNull(4)||rd.GetUInt64(4)!=1||
                    rd.IsDBNull(5)||!CanonicalId(rd.GetString(5))||!seenInstances.Add(rd.GetString(5)))
                    throw Fail("PRODUCER-MISMATCH","Unexpected mapping, consumed generation or invalid identity.");
            }
        }
        if(expected.Count!=0 || await Count("SELECT COUNT(*) FROM producer_identity")!=routes.Length)
            throw Fail("PRODUCER-MISMATCH","Incomplete registration.");
        if(apply && await Exec("DELETE FROM gateway_startup_guard WHERE id=1 AND owner_id=@o",("@o",temporaryOwner))!=1)
            throw Fail("PRODUCER-GUARD","Temporary slot changed; transaction not committed.");
        // Verify makes no SQL mutations; roll back its read snapshot.
        if(apply)await tx.CommitAsync(ct);else await tx.RollbackAsync(ct);
        Console.WriteLine(fresh?"[PASS] Initial producer registration committed":apply?"[PASS] Existing exact initial registration preserved":"[PASS] Read-only initial registration verified");
        foreach(var r in routes)Console.WriteLine($"[PASS] group={r.Group} channel={r.Channel} gateway={r.Gateway} epoch=1 unused");
        Console.WriteLine("[LIMIT] No external writer fence, runtime admission, epoch rotation or persistent guard release authorized.");
    }
}
