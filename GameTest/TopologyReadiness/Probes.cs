using Game.SchemaCompatibility;
using System.Diagnostics;
using MySqlConnector;
using StackExchange.Redis;
using Game.ZoneCommon;
using Game.GatewayServer;

internal sealed record HandoffRequest(int Group,int Source,int Target,ulong Account,ulong Character,Guid Reservation);
internal sealed class Probes(TopologyConfig cfg,Report report,int samples,bool pubsub,CancellationToken ct)
{
    private readonly HashSet<string> mysqlIdentities=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> redisIdentities=new(StringComparer.Ordinal);
    private static readonly string[] GameTables={
        "characters:char_id,account_id,name,hero_id","players:char_id,hero_id","character_account_gate:account_id",
        "player_items:char_id","player_currency:char_id","player_skill:char_id","player_pet:char_id","player_shop_buy:char_id",
        "player_package:char_id","player_mail:char_id","player_equip:char_id","player_quest:char_id","player_attendance:char_id",
        "player_growth:char_id","player_enhance:char_id",
        "world_account_session:account_id,owner_id","gateway_startup_guard:id,owner_id",
        "gateway_channel_startup_guard:group_id,channel_id,gateway_id,owner_id",
        "gateway_namespace_history:id","producer_identity:server_id,instance_epoch,instance_id",
        "gateway_recovery_producer_scope:server_id,group_id,channel_id,gateway_id",
        "gateway_diagnostic_run:server_id,instance_epoch,instance_id,group_id,channel_id,gateway_id",
        "gateway_recovery:recovery_id,server_id,instance_epoch,instance_id,kind,subject_id,owner_id,world_id,zone_id,zone_generation,ownership_epoch,transfer_id,recovery_phase,redis_lease_token,account_exposure,writer_coverage_version,zone_session_id,zone_final_revision,zone_removed_utc,zone_cancel_revision,zone_cancelled_utc,sql_released_utc,completed_utc",
        "player_ownership:char_id,ownership_epoch,transfer_id,phase","player_save_version:char_id,ownership_epoch,save_revision",
        "player_save_payload:char_id,ownership_epoch,save_revision,hash_version,payload_hash",
        "player_final_save_receipt:char_id,ownership_epoch,transfer_id,save_revision,hash_version,payload_hash",
        "player_final_receipt_producer:char_id,ownership_epoch,transfer_id,save_revision,server_id,instance_epoch,instance_id",
        "player_ownership_producer:char_id,server_id,instance_epoch,instance_id",
        "player_journal_receipt:operation_id,char_id,hash_version,payload_hash",
        "gateway_zone_account_owner:zone_recovery_id,account_recovery_id",
        "gateway_account_character_intent:account_recovery_id,char_id","gateway_zone_account_intent:zone_recovery_id,account_id",
        "gateway_entry_attempt:attempt_id,account_recovery_id,char_id,zone_recovery_id,dispatch_state"
    };
    internal async Task RunAsync(bool all,HandoffRequest? handoff)
    {
        await MySqlAsync(cfg.AccountDb,"global/account",null,null);
        await RedisAsync(cfg.GlobalRedis,"global",null,null,false);
        foreach(var g in cfg.Groups)
        {
            if(!all&&!g.Enabled) { report.Info("CFG13",$"g{g.Id}","store checks","disabled group skipped; use --all"); continue; }
            var h=handoff?.Group==g.Id?handoff:null;
            bool sqlProof=await MySqlAsync(g.Db,$"g{g.Id}",g,h);
            bool redisProof=await RedisAsync(g.Redis,$"g{g.Id}",g,h,pubsub);
            if(h!=null) report.Add("CFG15",$"g{g.Id}","combined observations",sqlProof&&redisProof,
                "not atomic; external fencing and destination revalidation required; transfer not enabled");
        }
    }
    private async Task<bool> MySqlAsync(string reference,string scope,Group? group,HandoffRequest? handoff)
    {
        try
        {
            var builder=cfg.MySql(reference);
            await using var db=new MySqlConnection(builder.ConnectionString);
            await db.OpenAsync(ct);
            string actual=Convert.ToString(await Scalar(db,"SELECT DATABASE()"))??"";
            int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
            bool same=MySqlSchemaCase.Matches(actual,builder.Database,caseMode);
            report.Add("CFG13",scope,"MySQL auth and database",same);
            if(!same) return false;
            string server=Convert.ToString(await Scalar(db,"SELECT @@server_uuid"))??"";
            bool unique=server.Length>0&&mysqlIdentities.Add(server+"/"+(caseMode==0?actual:actual.ToLowerInvariant()));
            report.Add("CFG13",scope,"MySQL physical database not shared",unique);
            if(!unique) return false;
            string[] tables=group==null?new[]{"accounts:account_id,name,password_hash,created_at"}:GameTables;
            bool schema=true;
            foreach(string spec in tables)
            {
                string[] parts=spec.Split(':');
                try
                {
                    await using var cmd=db.CreateCommand();
                    cmd.CommandText="SELECT "+parts[1]+" FROM "+parts[0]+" LIMIT 0";
                    await using(var reader=await cmd.ExecuteReaderAsync(ct)) { }
                    var engine=Convert.ToString(await Scalar(db,"SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@name",("@name",parts[0])));
                    bool ok=string.Equals(engine,"InnoDB",StringComparison.OrdinalIgnoreCase);
                    report.Add("CFG13",scope,"schema "+parts[0],ok,ok?"required columns and InnoDB":"not InnoDB or missing metadata");
                    schema &=ok;
                }
                catch(Exception ex) { schema=false; report.Add("CFG13",scope,"schema "+parts[0],false,ex.GetType().Name); }
            }
            // Critical uniqueness invariants, not simply table existence.
            var keys=group==null?new[]{("accounts","account_id")}:new[]{
                ("world_account_session","account_id"),("player_ownership","char_id"),("player_save_version","char_id"),
                ("gateway_channel_startup_guard","group_id,channel_id"),("gateway_recovery","recovery_id"),
                ("gateway_diagnostic_run","server_id,instance_epoch"),("producer_identity","server_id")};
            foreach(var (table,expected) in keys)
            {
                string? key=Convert.ToString(await Scalar(db,@"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ',') FROM information_schema.STATISTICS
                    WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@name AND INDEX_NAME='PRIMARY'",("@name",table)));
                bool ok=key==expected; schema &=ok; report.Add("CFG13",scope,"primary key "+table,ok);
            }
            await Latency(scope,"MySQL",async()=>{_ = await Scalar(db,"SELECT 1");});
            if(group==null||!schema) return false;
            await Inventory(db,group,scope);
            return handoff!=null&&await CheckHandoff(db,group,handoff,scope);
        }
        catch(Exception ex) { report.Add("CFG13",scope,"MySQL observation failed",false,ex.GetType().Name); return false; }
    }
    private async Task<object?> Scalar(MySqlConnection db,string sql,params (string Name,object Value)[] args)
    {
        ct.ThrowIfCancellationRequested();
        await using var cmd=db.CreateCommand(); cmd.CommandText=sql; cmd.CommandTimeout=5;
        foreach(var (name,value) in args) cmd.Parameters.AddWithValue(name,value);
        return await cmd.ExecuteScalarAsync(ct);
    }
    private async Task<long> Count(MySqlConnection db,string sql,params (string,object)[] args)=>Convert.ToInt64(await Scalar(db,sql,args));
    private async Task Inventory(MySqlConnection db,Group g,string scope)
    {
        var queries=new (string Name,string Sql)[]{
            ("DB-wide startup guards","SELECT COUNT(*) FROM gateway_startup_guard"),
            ("channel startup guards","SELECT COUNT(*) FROM gateway_channel_startup_guard"),
            ("account claims","SELECT COUNT(*) FROM world_account_session"),
            ("nonreleased ownership","SELECT COUNT(*) FROM player_ownership WHERE phase<>0"),
            ("version mismatch","SELECT COUNT(*) FROM player_ownership o LEFT JOIN player_save_version v ON v.char_id=o.char_id LEFT JOIN players p ON p.char_id=o.char_id WHERE v.char_id IS NULL OR p.char_id IS NULL OR v.ownership_epoch<>o.ownership_epoch"),
            ("unresolved recovery","SELECT COUNT(*) FROM gateway_recovery WHERE recovery_phase<>2"),
            ("unmapped unresolved recovery","SELECT COUNT(*) FROM gateway_recovery r LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=r.server_id WHERE r.recovery_phase<>2 AND (s.server_id IS NULL OR s.group_id<>r.world_id OR r.world_id<>@group)"),
            ("unacknowledged journal receipts","SELECT COUNT(*) FROM player_journal_receipt"),
            ("diagnostic run provenance mismatch",@"SELECT COUNT(*) FROM gateway_diagnostic_run d
                LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
                LEFT JOIN producer_identity p ON p.server_id=d.server_id
                WHERE d.group_id<>@group OR s.server_id IS NULL OR s.group_id<>d.group_id OR s.channel_id<>d.channel_id OR s.gateway_id<>d.gateway_id
                OR p.server_id IS NULL OR p.instance_epoch<d.instance_epoch OR (p.instance_epoch=d.instance_epoch AND p.instance_id<>d.instance_id)")};
        foreach(var (name,sql) in queries)
        {
            long n=await Count(db,sql,("@group",g.Id));
            report.Add("CFG14",scope,name,n==0,$"count={n}; offline cleanliness only");
        }
        // Actual mapped producer IDs must correspond to the configured channel/gateway.
        await using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="SELECT group_id,channel_id,gateway_id FROM gateway_recovery_producer_scope LIMIT 4097";
            await using var reader=await cmd.ExecuteReaderAsync(ct); int n=0,bad=0;
            while(await reader.ReadAsync(ct))
            {
                n++; if(reader.GetUInt32(0)!=g.Id||!g.Channels.Any(c=>c.Id==reader.GetUInt32(1)&&c.Gateway==reader.GetUInt32(2))) bad++;
            }
            report.Add("CFG14",scope,"producer topology mappings",n<=4096&&bad==0,$"observed={n}, invalid={bad}");
        }
        // Provisioning observations only: never create identities or advance epochs here.
        long orphanMappings=await Count(db,@"SELECT COUNT(*) FROM gateway_recovery_producer_scope s
            LEFT JOIN producer_identity p ON p.server_id=s.server_id WHERE p.server_id IS NULL");
        report.Add("HF1D-PROVISION",scope,"producer mappings reference identities",orphanMappings==0,$"orphanMappings={orphanMappings}");
        long unmapped=await Count(db,@"SELECT COUNT(*) FROM producer_identity p
            LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=p.server_id WHERE s.server_id IS NULL");
        report.Info("HF1D-PROVISION",scope,"unmapped producer identities",$"count={unmapped}; historical provenance review required before mapping");
        foreach(var c in g.Channels)
        {
            string channelScope=$"{scope}/c{c.Id}";
            await using var cmd=db.CreateCommand();
            cmd.CommandText=@"SELECT s.server_id,p.instance_epoch,p.instance_id FROM gateway_recovery_producer_scope s
                LEFT JOIN producer_identity p ON p.server_id=s.server_id
                WHERE s.group_id=@group AND s.channel_id=@channel AND s.gateway_id=@gateway";
            cmd.Parameters.AddWithValue("@group",g.Id);
            cmd.Parameters.AddWithValue("@channel",c.Id);
            cmd.Parameters.AddWithValue("@gateway",c.Gateway);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))
            {
                report.Info("HF1D-PROVISION",channelScope,"producer registration","MISSING; provisioning required; writer authorization not established");
                continue;
            }
            bool valid=Guid.TryParseExact(reader.GetString(0),"N",out var server)&&server!=Guid.Empty
                && !reader.IsDBNull(1)&&reader.GetUInt64(1)>0&&!reader.IsDBNull(2)
                && Guid.TryParseExact(reader.GetString(2),"N",out var instance)&&instance!=Guid.Empty;
            if(await reader.ReadAsync(ct)) valid=false;
            report.Add("HF1D-PROVISION",channelScope,"producer registration integrity",valid,
                valid?"registered identity observed; runtime binding and external fence not verified":"invalid or ambiguous identity; provisioning blocked");
        }
        foreach(var c in g.Channels)
        {
            long n=await Count(db,@"SELECT COUNT(*) FROM gateway_recovery r JOIN gateway_recovery_producer_scope s ON s.server_id=r.server_id
                WHERE s.group_id=@group AND s.channel_id=@channel AND s.gateway_id=@gateway AND r.world_id=@group AND r.recovery_phase<>2",
                ("@group",g.Id),("@channel",c.Id),("@gateway",c.Gateway));
            report.Add("CFG14",$"{scope}/c{c.Id}","scoped pending records",n==0,$"count={n}");
        }
    }
    private async Task<bool> CheckHandoff(MySqlConnection db,Group g,HandoffRequest h,string scope)
    {
        var src=g.Channels.SingleOrDefault(c=>c.Id==h.Source); var dst=g.Channels.SingleOrDefault(c=>c.Id==h.Target);
        if(src==null||dst==null||src.Id==dst.Id||h.Account==0||h.Character==0||h.Reservation==Guid.Empty)
        {report.Add("CFG15",scope,"handoff arguments",false);return false;}
        // Exact current ownership version, final-save receipt and its producer,
        // zone removal, linked account and completed release. No cancellation substitute.
        long n=await Count(db,HandoffSql.Query,("@group",g.Id),("@source",src.Id),("@gateway",src.Gateway),
            ("@account",h.Account),("@char",h.Character),("@reservation",h.Reservation.ToString("N")));
        report.Add("CFG15",scope,"exact completed SQL handoff evidence",n==1,"matches="+n+"; no writes");
        return n==1;
    }
    private async Task<bool> RedisAsync(string reference,string scope,Group? g,HandoffRequest? h,bool eventTest)
    {
        try
        {
            var options=cfg.Redis(reference);
            using var mux=await ConnectionMultiplexer.ConnectAsync(options).WaitAsync(ct);
            var db=mux.GetDatabase();
            await db.PingAsync().WaitAsync(ct);
            _=await db.KeyExistsAsync("mmorpg:diagnostic:readonly:"+Guid.NewGuid().ToString("N")).WaitAsync(ct);
            report.Add("CFG13",scope,"Redis auth, PING, selected DB command",true);
            // Redis INFO is read-only; use server run identifier to find aliases.
            var info=(string?)await db.ExecuteAsync("INFO","server").WaitAsync(ct)??"";
            string? run=info.Split('\n').Select(x=>x.Trim()).FirstOrDefault(x=>x.StartsWith("run_id:",StringComparison.Ordinal));
            bool distinct=run!=null&&redisIdentities.Add(run+"/"+db.Database);
            report.Add("CFG13",scope,"Redis physical database not shared",distinct,"server identity + selected DB");
            await Latency(scope,"Redis",async()=>{_ = await db.PingAsync().WaitAsync(ct);});
            if(g!=null)
            {
                // Inspect both deployed and future lease namespaces, including disabled channels.
                foreach(var channel in g.Channels)
                {
                    ct.ThrowIfCancellationRequested();
                    var route=new TopologyScope(g.Id,channel.Id,channel.Gateway);
                    string legacy=FormattableString.Invariant($"mmorpg:world:{g.Id}:gateway:{channel.Gateway}:lease");
                    foreach(var (kind,key) in new[]{("legacy",legacy),("scoped",route.GatewayLeaseKey)})
                    {
                        bool exists=await db.KeyExistsAsync(key).WaitAsync(ct);
                        report.Add("HF5",$"{scope}/c{channel.Id}",kind+" Gateway startup lease absent",!exists,
                            "read-only observation; absence is not external writer fencing");
                    }
                }
            }
            if(g!=null&&eventTest) await PubSubAsync(options,mux,g,scope);
            else if(g!=null) report.Info("CFG17",scope,"Pub/Sub","not requested; use --pubsub");
            if(h==null||g==null) return false;
            bool absent=!await db.KeyExistsAsync(FormattableString.Invariant($"mmorpg:world:{g.Id}:account:{h.Account}:lease")).WaitAsync(ct);
            report.Add("CFG15",scope,"account Redis lease absent",absent,"observed only; may change immediately");
            return distinct&&absent;
        }
        catch(Exception ex) {report.Add("CFG13",scope,"Redis observation failed",false,ex.GetType().Name);return false;}
    }
    private async Task PubSubAsync(ConfigurationOptions options,ConnectionMultiplexer receiver,Group g,string scope)
    {
        try
        {
            // Unique diagnostic literal topic. Never publish to the real game channel.
            var diagnostic=Guid.NewGuid();
            var id=Guid.NewGuid(); var origin=g.Channels[0];
            bool Known(int c,int w)=>g.Channels.Any(x=>x.Id==c&&x.Gateway==w);
            var payload=new GroupEventEnvelope(1,id,g.Id,origin.Id,origin.Gateway,"mail-changed",1,"",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await using var subscription=await GroupEventSubscription.StartAsync(receiver.GetSubscriber(),g.Id,Known,diagnostic);
            using var publisher=await ConnectionMultiplexer.ConnectAsync(options).WaitAsync(ct);
            long listeners=await GroupEventSubscription.PublishAsync(publisher.GetSubscriber(),g.Id,payload,Known,diagnostic).WaitAsync(ct);
            var delivered=await subscription.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5),ct);
            report.Add("CFG17",scope,"isolated Pub/Sub round trip",listeners>0&&delivered==payload,"ephemeral test topic; no gameplay dispatch");
        }
        catch(Exception ex) {report.Add("CFG17",scope,"isolated Pub/Sub round trip",false,ex.GetType().Name);}
    }
    private async Task Latency(string scope,string kind,Func<Task> op)
    {
        var times=new double[samples];
        for(int i=0;i<samples;i++){var sw=Stopwatch.StartNew();await op();times[i]=sw.Elapsed.TotalMilliseconds;}
        Array.Sort(times);
        report.Info("CFG18",scope,kind+" sequential probe latency",FormattableString.Invariant($"n={samples}; min={times[0]:F2} ms; p50={times[(samples-1)/2]:F2} ms; max={times[^1]:F2} ms; not load test"));
    }
}
