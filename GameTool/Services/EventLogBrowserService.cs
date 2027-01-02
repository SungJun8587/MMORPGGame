using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

// No connection strings in configuration, UI, exception messages or local history.
internal static class EventLogBrowserService
{
    internal sealed record Target(int GroupId, string Database, string Host, uint Port, string WriterUser, bool Enabled, string? ConfiguredReader=null)
    {
        public string ReaderUser => ConfiguredReader ?? WriterUser+"_ro";
        public string EnvironmentName => "MMORPG_LOGDB_" + (GroupId == 0 ? "GLOBAL" : "GROUP" + GroupId.ToString("D2", CultureInfo.InvariantCulture)) + "_READONLY_CONNECTION";
        public override string ToString() => (GroupId == 0 ? "Global" : $"그룹 {GroupId:D2}") + $" ({Database})" + (Enabled ? "" : " · 비활성/과거");
    }
    internal enum Mode { Events, LinkedReasons }
    internal sealed record Filter(Target Target, Mode Mode, DateTime FromUtc, DateTime ToUtc, long? Account,
        long? Character, int? Channel, EventCategory? Category, string Reason, Guid? Transaction,
        Guid? Correlation, int PageSize, long GainThreshold);
    internal sealed record Cursor(DateTime Utc, string EventId, int Action);
    internal sealed record Row(Cursor Key, int Version, string Category, string Kind, string Result,
        string Account, string Character, string Channel, string Transaction, string Correlation, string Reason,
        string Asset, long? Delta, long? Before, long? After, string Review, string Payload, string LogId="", string CreatedUtc="");
    internal sealed record Page(Row[] Rows, Cursor? Next);
    internal sealed record Query(string Sql, Dictionary<string,object> Args);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonDocument Load(string path)
    {
        var doc = JsonDocument.Parse(File.ReadAllText(path));
        try { CheckUnique(doc.RootElement); return doc; }
        catch { doc.Dispose(); throw; }
    }
    private static void CheckUnique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in node.EnumerateObject())
            { if (!seen.Add(p.Name)) throw new InvalidDataException("중복 JSON 키"); CheckUnique(p.Value); }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var x in node.EnumerateArray()) CheckUnique(x);
    }
    private static string Required(JsonElement e, string key)
    {
        string? s = e.GetProperty(key).GetString();
        return !string.IsNullOrWhiteSpace(s) ? s : throw new InvalidDataException("필수 토폴로지 값 누락");
    }
    internal static Target[] LoadTargets(string root)=>LoadTargetsFromConfig(Path.Combine(root, "GameServer", "Config"));
    internal static Target[] LoadTargetsFromConfig(string dir)
    {
        using var topology = Load(Path.Combine(dir, "ServerTopology.json"));
        using var infra = Load(Path.Combine(dir, "Infrastructure.json"));
        var t = topology.RootElement; var i = infra.RootElement;
        var groupMap=t.GetProperty("Groups").EnumerateArray().ToDictionary(g=>g.GetProperty("GroupId").GetInt32().ToString(CultureInfo.InvariantCulture),g=>Required(g,"LogDB"));
        using var log=JsonDocument.Parse(JsonSerializer.Serialize(new { SchemaVersion=1, GlobalLogDB=Required(t.GetProperty("Global"),"LogDB"), Groups=groupMap }));
        var l=log.RootElement;
        var legacy=Path.Combine(dir,"LogServerTopology.json");
        if(File.Exists(legacy)) { using var old=Load(legacy); var o=old.RootElement; if(o.GetProperty("SchemaVersion").GetInt32()!=1 || Required(o,"GlobalLogDB")!=Required(l,"GlobalLogDB") || o.GetProperty("Groups").EnumerateObject().Count()!=groupMap.Count || groupMap.Any(p=>Required(o.GetProperty("Groups"),p.Key)!=p.Value)) throw new InvalidDataException("LogDB mapping mismatch"); }
        if (new[] {t,l,i}.Any(x => x.GetProperty("SchemaVersion").GetInt32() != 1))
            throw new InvalidDataException("지원하지 않는 토폴로지 버전");
        var sources=i.GetProperty("MySql"); var logSources=sources;
        var logRefs=new[]{Required(l,"GlobalLogDB")}.Concat(l.GetProperty("Groups").EnumerateObject().Select(p=>p.Value.GetString()!)).ToHashSet(StringComparer.Ordinal);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in sources.EnumerateObject())
        {
            if(logRefs.Contains(p.Name)) continue;
            if(!names.Add(Required(p.Value,"Database"))) throw new InvalidDataException("DB 이름 충돌");
        }
        var mappings=l.GetProperty("Groups");
        if(logRefs.Contains(Required(t.GetProperty("Global"),"GlobalDB")) || t.GetProperty("Groups").EnumerateArray().Any(g=>logRefs.Contains(Required(g,"GameDB")))) throw new InvalidDataException("LogDB 참조 충돌");
        var ids=new HashSet<int>(); var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets=new List<Target>();
        void Add(int id,string alias,bool enabled)
        {
            if(!aliases.Add(alias)) throw new InvalidDataException("중복 LogDB 매핑");
            var db=logSources.GetProperty(alias);
            string name=Required(db,"Database"), host=Required(db,"Host"), writer=Required(db,"User");
            uint port=db.GetProperty("Port").GetUInt32();
            if(!names.Add(name) || port is 0 or > 65535 || host.Contains(',') ||
                !System.Text.RegularExpressions.Regex.IsMatch(name,@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z"))
                throw new InvalidDataException("LogDB 대상 충돌 또는 잘못된 주소");
            targets.Add(new(id,name,host,port,writer,enabled,db.TryGetProperty("ReaderUser",out var reader)?reader.GetString():null));
        }
        Add(0,Required(l,"GlobalLogDB"),true);
        foreach(var g in t.GetProperty("Groups").EnumerateArray())
        {
            int id=g.GetProperty("GroupId").GetInt32();
            if(id<=0 || !ids.Add(id)) throw new InvalidDataException("잘못된 그룹 ID");
            Add(id,Required(mappings,id.ToString(CultureInfo.InvariantCulture)),g.GetProperty("Enabled").GetBoolean());
        }
        if(mappings.EnumerateObject().Count()!=ids.Count) throw new InvalidDataException("그룹 LogDB 매핑 불일치");
        return targets.OrderBy(x=>x.GroupId).ToArray();
    }

    internal static void Validate(Filter f)
    {
        if(f.FromUtc.Kind!=DateTimeKind.Utc || f.ToUtc.Kind!=DateTimeKind.Utc ||
           f.ToUtc<=f.FromUtc || f.ToUtc-f.FromUtc>TimeSpan.FromDays(31) ||
           f.Account is <=0 || f.Character is <=0 || f.Channel is <=0 || f.PageSize is <1 or >100 ||
           f.GainThreshold<0 || f.Reason.Length>80 || f.Transaction==Guid.Empty || f.Correlation==Guid.Empty)
            throw new ArgumentException("조회 범위 또는 필터가 잘못되었습니다 (최대 31일, 100건/페이지).");
        if(f.Target.GroupId==0 && (f.Mode!=Mode.Events || f.Character!=null || f.Channel!=null ||
            f.Transaction!=null || f.Category is not (null or EventCategory.Account or EventCategory.Auth)))
            throw new ArgumentException("Global은 계정/인증 기록만 조회합니다.");
        if(f.Mode==Mode.LinkedReasons && (f.Target.GroupId<=0 || f.Category!=null || (f.Character==null && f.Transaction==null)))
            throw new ArgumentException("연결 사유 조회에는 캐릭터 ID 또는 TransactionId가 필요하며 분류는 전체로 지정하세요.");
    }

    // Only fixed SQL fragments are concatenated. Every operator-supplied value is a parameter.
    private const string Tx = "COALESCE(e.currency_transaction_id,JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Economy.TransactionId')),JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.EquipmentOwnership.TransactionId')),NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.SaveReason.TransactionId')),'null'))";
    private const string Reason = "COALESCE(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Gameplay.Reason')),JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Economy.Reason')),JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Currency.Reason')))";
    private const string Columns = "e.occurred_utc,e.event_id,e.event_version,e.category,e.event_kind,e.result,e.account_id,e.character_id,e.channel_id,";
    private const string BoundedPayload = "CASE WHEN OCTET_LENGTH(e.payload)<=262144 THEN e.payload ELSE NULL END";
    internal static Query Build(Filter f, Cursor? cursor, bool numeric=false)
    {
        Validate(f);
        var args=new Dictionary<string,object> {["@group"]=f.Target.GroupId,["@from"]=f.FromUtc,["@to"]=f.ToUtc,["@limit"]=f.PageSize+1};
        var where=new List<string> {"e.group_id=@group","e.occurred_utc>=@from","e.occurred_utc<@to"};
        void FilterBy(string sql,string name,object? value)
        { if(value!=null) { where.Add(sql); args.Add(name,value); } }
        FilterBy("e.account_id=@account","@account",f.Account);
        FilterBy("e.character_id=@character","@character",f.Character);
        FilterBy("e.channel_id=@channel","@channel",f.Channel);
        FilterBy("e.category=@category","@category",f.Category?.ToString());
        bool linked=f.Mode==Mode.LinkedReasons;
        if(f.Target.GroupId==0) where.Add("e.category IN ('Account','Auth')");
        string select, from, order;
        if(!linked)
        {
            select=Columns+Tx+",e.correlation_id,"+Reason+",0,"+BoundedPayload;
            from="log_events e";
            FilterBy(Tx+"=@tx","@tx",f.Transaction?.ToString("D"));
            FilterBy("e.correlation_id=@corr","@corr",f.Correlation?.ToString("D"));
            FilterBy(Reason+"=@reason","@reason",f.Reason.Length==0?null:f.Reason);
            order="e.occurred_utc DESC,e.event_id DESC";
        }
        else
        {
            // Exact v5 reconciliation contract, including exclusion of conflicting stage/version rows.
            select=Columns+"g.transaction_id,a.correlation_id,a.reason,a.action_index,"+
                "JSON_OBJECT('CandidateEventId',c.event_id,'CommittedEventId',g.event_id,'LedgerId',g.ledger_id,"+
                "'OwnershipEpoch',g.ownership_epoch,'BaseRevision',g.base_revision,'SaveRevision',g.save_revision,"+
                "'Action',JSON_EXTRACT(ce.payload,CONCAT('$.Event.SaveReason.Actions[',a.action_index-1,']')))";
            from="""
                log_save_reason_evidence c
                JOIN log_save_reason_evidence g ON g.group_id=c.group_id AND g.character_id=c.character_id
                  AND g.ownership_epoch=c.ownership_epoch AND g.save_revision=c.save_revision
                  AND g.channel_id=c.channel_id AND g.base_revision=c.base_revision
                  AND g.stage=2 AND g.before_hash=c.before_hash AND g.after_hash=c.after_hash
                JOIN log_events ce ON ce.event_id=c.event_id
                JOIN log_events e ON e.event_id=g.event_id
                CROSS JOIN JSON_TABLE(ce.payload,'$.Event.SaveReason.Actions[*]' COLUMNS(
                  action_index FOR ORDINALITY, correlation_id CHAR(36) PATH '$.CorrelationId',
                  reason VARCHAR(40) PATH '$.Reason')) a
                """;
            where.AddRange(new[]{"c.stage=1","c.group_id=@group","e.character_id=g.character_id","e.channel_id=g.channel_id",
                "ce.group_id=c.group_id","ce.character_id=c.character_id","ce.channel_id=c.channel_id",
                "JSON_EXTRACT(ce.payload,'$.Event.SaveReason.Before')=JSON_EXTRACT(e.payload,'$.Event.SaveReason.Before')",
                "JSON_EXTRACT(ce.payload,'$.Event.SaveReason.After')=JSON_EXTRACT(e.payload,'$.Event.SaveReason.After')",
                "NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=c.group_id AND x.character_id=c.character_id AND x.ownership_epoch=c.ownership_epoch AND x.save_revision=c.save_revision AND x.stage=1 AND x.event_id<>c.event_id)",
                "NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=g.group_id AND x.character_id=g.character_id AND x.ownership_epoch=g.ownership_epoch AND x.save_revision=g.save_revision AND x.stage=2 AND x.event_id<>g.event_id)"});
            FilterBy("g.transaction_id=@tx","@tx",f.Transaction?.ToString("D"));
            FilterBy("a.correlation_id=@corr","@corr",f.Correlation?.ToString("D"));
            FilterBy("a.reason=@reason","@reason",f.Reason.Length==0?null:f.Reason);
            order="e.occurred_utc DESC,e.event_id DESC,a.action_index DESC";
        }
        if(numeric)
        {
            from+=" JOIN log_event_receipts r ON r.event_id=UNHEX(REPLACE(e.event_id,'-','')) AND r.group_id=e.group_id AND r.occurred_utc=e.occurred_utc";
            select+=",r.log_id,DATE_FORMAT(r.created_utc,'%Y-%m-%d %H:%i:%s.%f')";
        }
        else select+=",NULL,DATE_FORMAT(e.ingested_utc,'%Y-%m-%d %H:%i:%s.%f')";
        if(cursor!=null)
        {
            where.Add("(e.occurred_utc<@cursorUtc OR (e.occurred_utc=@cursorUtc AND (e.event_id<@cursorId"+
                (linked?" OR (e.event_id=@cursorId AND a.action_index<@cursorAction)":"")+")))");
            args.Add("@cursorUtc",cursor.Utc); args.Add("@cursorId",cursor.EventId);
            if(linked) args.Add("@cursorAction",cursor.Action);
        }
        return new("SELECT "+select+" FROM "+from+" WHERE "+string.Join(" AND ",where)+" ORDER BY "+order+" LIMIT @limit",args);
    }
    internal static string FormatPayload(string payload)
    {
        if(payload.Length==0) return "원문 없음 또는 256 KiB 상한 초과";
        try { using var doc=JsonDocument.Parse(payload); return JsonSerializer.Serialize(doc.RootElement,Pretty); }
        catch(JsonException) { return "JSON 원문 파싱 실패"; }
    }
    internal static Row Summarize(Row row,long threshold)
    {
        if(row.Payload.Length==0) return row;
        try
        {
            using var doc=JsonDocument.Parse(row.Payload);
            if(!doc.RootElement.TryGetProperty("Event",out var e))
            {
                if(doc.RootElement.TryGetProperty("Action",out var action)&&action.TryGetProperty("Assets",out var assets)&&assets.ValueKind==JsonValueKind.Array)
                    return row with {Asset=$"{assets.GetArrayLength()}개 변화"};
                return row;
            }
            JsonElement a;
            if(!e.TryGetProperty("Economy",out a) || a.ValueKind!=JsonValueKind.Object)
                if(!e.TryGetProperty("Currency",out a) || a.ValueKind!=JsonValueKind.Object) return row;
            long? Num(string name)=>a.TryGetProperty(name,out var x)&&x.ValueKind==JsonValueKind.Number&&x.TryGetInt64(out var n)?n:null;
            string Str(string name)=>a.TryGetProperty(name,out var x)&&x.ValueKind!=JsonValueKind.Null?x.ToString():"";
            long? delta=Num("Delta"),before=Num("BalanceBefore")??Num("QuantityBefore"),after=Num("BalanceAfter")??Num("QuantityAfter");
            string asset=Str("CurrencyType"); if(asset.Length==0) asset=Str("CurrencyId"); if(asset.Length==0) asset=Str("ItemId");
            string review="";
            if(delta.HasValue&&before.HasValue&&after.HasValue)
            {
                if((decimal)before.Value+delta.Value!=after.Value||before<0||after<0) review="잔액 산술 불일치";
                if(threshold>0&&delta>=threshold) review+=(review.Length==0?"":" / ")+"증가량 기준 초과";
            }
            return row with {Asset=asset,Delta=delta,Before=before,After=after,Review=review};
        }
        catch(JsonException) { return row with {Review="JSON 확인 필요"}; }
    }
    internal static async Task<Page> ReadAsync(Filter f,Cursor? cursor,CancellationToken ct)
    {
        var query=Build(f,cursor);
#if GAMETOOL_MYSQL
        await using var db=await OpenReadOnlyAsync(f.Target,ct).ConfigureAwait(false);
        bool numeric=await HasNumericProjectionAsync(db,null,f.Target,ct).ConfigureAwait(false);
        if(numeric)query=Build(f,cursor,true);
        using var command=new MySqlCommand(query.Sql,db);
        foreach(var x in query.Args) command.Parameters.AddWithValue(x.Key,x.Value);
        using var data=await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows=new List<Row>();
        string Value(int index)=>data.IsDBNull(index)?"":Convert.ToString(data.GetValue(index),CultureInfo.InvariantCulture)??"";
        while(await data.ReadAsync(ct).ConfigureAwait(false))
        {
            var key=new Cursor(DateTime.SpecifyKind(data.GetDateTime(0),DateTimeKind.Utc),Value(1),Convert.ToInt32(data.GetValue(12),CultureInfo.InvariantCulture));
            var row=new Row(key,data.GetInt32(2),Value(3),Value(4),Value(5),Value(6),Value(7),Value(8),
                Value(9),Value(10),Value(11),"",null,null,null,"",Value(13),Value(14),Value(15));
            rows.Add(Summarize(row,f.GainThreshold));
        }
        bool more=rows.Count>f.PageSize;
        if(more) rows.RemoveAt(rows.Count-1);
        // Page-local review hint, NOT deduplication or proof of duplicate payouts.
        var duplicates=rows.Where(r=>r.Version==2&&r.Transaction.Length>0&&r.Asset.Length>0&&r.Delta>0)
            .GroupBy(r=>(r.Transaction,r.Character,r.Category,r.Asset)).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        for(int n=0;n<rows.Count;n++)
        {
            var r=rows[n];
            if(r.Version==2&&r.Delta>0&&duplicates.Contains((r.Transaction,r.Character,r.Category,r.Asset)))
                rows[n]=r with {Review=(r.Review.Length==0?"":r.Review+" / ")+"현재 페이지 동일 거래·자산 증가 반복"};
        }
        return new(rows.ToArray(),more?rows[^1].Key:null);
#else
        await Task.CompletedTask;
        throw new NotSupportedException("MySqlConnector 미포함 빌드입니다. SharedPackages.props 및 SkipMySql 설정을 확인하세요.");
#endif
    }
#if GAMETOOL_MYSQL
    internal static async Task<bool> HasNumericProjectionAsync(MySqlConnection db,MySqlTransaction? tx,Target target,CancellationToken ct)
    {
        using var exists=new MySqlCommand("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='log_numeric_state' AND table_type='BASE TABLE'",db,tx);
        if(Convert.ToInt64(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false),CultureInfo.InvariantCulture)==0)
        {
            using var orphan=new MySqlCommand("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='log_event_receipts'",db,tx);
            if(Convert.ToInt64(await orphan.ExecuteScalarAsync(ct).ConfigureAwait(false),CultureInfo.InvariantCulture)!=0)
                throw new InvalidDataException("숫자형 로그 상태 테이블 누락");
            return false;
        }
        using var state=new MySqlCommand("SELECT COUNT(*) FROM log_numeric_state WHERE singleton=1 AND group_id=@group AND feature_version=1",db,tx);
        state.Parameters.AddWithValue("@group",target.GroupId);
        if(Convert.ToInt64(await state.ExecuteScalarAsync(ct).ConfigureAwait(false),CultureInfo.InvariantCulture)!=1)
            throw new InvalidDataException("숫자형 로그 마이그레이션 미완료 또는 그룹 불일치");
        return true;
    }
    internal static async Task<MySqlConnection> OpenReadOnlyAsync(Target target,CancellationToken ct)
    {
        string? raw=Environment.GetEnvironmentVariable(target.EnvironmentName);
        if(string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("읽기 전용 연결 환경 변수가 없습니다.");
        var settings=new MySqlConnectionStringBuilder(raw);
        if(!string.Equals(settings.Database,target.Database,StringComparison.Ordinal) ||
           !string.Equals(settings.Server,target.Host,StringComparison.OrdinalIgnoreCase) || settings.Port!=target.Port ||
           string.IsNullOrWhiteSpace(settings.UserID) || !string.Equals(settings.UserID,target.ReaderUser,StringComparison.Ordinal))
            throw new InvalidOperationException("LogDB 대상 또는 전용 읽기 계정이 일치하지 않습니다.");
        bool local=string.Equals(settings.Server,"localhost",StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(settings.Server,out var address)&&IPAddress.IsLoopback(address));
        if(!local && settings.SslMode!=MySqlSslMode.VerifyFull)
            throw new InvalidOperationException("원격 LogDB는 SslMode=VerifyFull이 필요합니다.");
        settings.Pooling=false; settings.PersistSecurityInfo=false; settings.ConnectionTimeout=5; settings.DefaultCommandTimeout=15;
        settings.AllowLoadLocalInfile=false;
        var db=new MySqlConnection(settings.ConnectionString);
        try
        {
            await db.OpenAsync(ct).ConfigureAwait(false);
            using(var ro=new MySqlCommand("SET SESSION TRANSACTION READ ONLY",db))
                await ro.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            int caseMode=await Game.SchemaCompatibility.MySqlSchemaCase.ModeAsync(db,ct);
            using(var identity=new MySqlCommand("SELECT DATABASE(),singleton,scope_kind,group_id,schema_version FROM log_scope",db))
            using(var reader=await identity.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if(!await reader.ReadAsync(ct).ConfigureAwait(false)||!Game.SchemaCompatibility.MySqlSchemaCase.Matches(reader.GetString(0),target.Database,caseMode)||
                   reader.GetInt32(1)!=1||reader.GetString(2)!=(target.GroupId==0?"Global":"Group")||
                   reader.GetInt32(3)!=target.GroupId||reader.GetInt32(4)!=1||await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new InvalidDataException("LogDB 그룹 또는 스키마 불일치");
            }
            return db;
        }
        catch { await db.DisposeAsync().ConfigureAwait(false); throw; }
    }
#endif
#if GAMETOOL_MYSQL
    internal const bool Supported=true;
#else
    internal const bool Supported=false;
#endif
}
