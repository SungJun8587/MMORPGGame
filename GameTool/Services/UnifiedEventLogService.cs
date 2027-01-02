using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using static Core.EventLog.LogArchiveSearch;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

// One filter contract and one result format; DB reads reuse the existing scoped read-only connection.
internal static class UnifiedEventLogService
{
    internal const int MaxCandidates=2000,MaxPayloadBytes=2*1024*1024,PageSize=32;
    internal const long MaxPayloadBudget=64L*1024*1024;
    internal enum SearchMode { Archive,Live,Combined }
    internal sealed record Query(string Sql,Dictionary<string,object> Args);
    internal sealed record Cursor(DateTime Utc,string EventId);
    internal sealed record LiveResult(Row[] Rows,int Scanned,int Skipped,bool Limited,bool Numeric);
    internal sealed record UnifiedResult(Row[] Rows,int VerifiedArchives,int FailedArchives,bool LiveRequested,
        bool LiveSucceeded,int LiveScanned,int LiveSkipped,bool Numeric,bool Limited,string[] Errors,IndexStats? Index=null);
    internal static void Validate(EventLogBrowserService.Target target,Filter filter,SearchMode mode)
    {
        ValidateFilter(filter);
        if(target.GroupId!=filter.GroupId||target.Database!=filter.Database||!Enum.IsDefined(mode))
            throw new ArgumentException("LogDB 대상 불일치");
        if(mode!=SearchMode.Archive&&(filter.ToUtc-filter.FromUtc>TimeSpan.FromDays(31)||
            (filter.GroupId==0&&(filter.Character!=null||filter.Channel!=null||filter.Transaction!=null||
               filter.Category is not (null or EventCategory.Account or EventCategory.Auth)))))
            throw new ArgumentException("현재 LogDB는 최대 31일, Global은 계정/인증만 조회합니다.");
    }
    // No user text in SQL. The JSON keyword is applied using the same typed JSON predicate as archives.
    private const string Tx="COALESCE(e.currency_transaction_id,NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Economy.TransactionId')),'null'),NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.EquipmentOwnership.TransactionId')),'null'),NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.SaveReason.TransactionId')),'null'))";
    private const string Payload="CAST(e.payload AS CHAR CHARACTER SET utf8mb4)";
    private const string ReceiptMatch="r.payload_hash=e.payload_hash AND r.group_id=e.group_id AND r.event_version=e.event_version AND r.category=e.category AND r.result=e.result AND r.occurred_utc=e.occurred_utc AND r.log_date=DATE(e.occurred_utc) AND r.created_utc=e.ingested_utc AND r.account_id <=> e.account_id AND r.character_id <=> e.character_id AND r.channel_id=e.channel_id AND r.zone_id=e.zone_id";
    internal static Query Build(EventLogBrowserService.Target target,Filter f,bool numeric,Cursor? cursor=null,int take=PageSize)
    {
        Validate(target,f,SearchMode.Live);
        if(take is <1 or >PageSize)throw new ArgumentOutOfRangeException(nameof(take));
        // DATETIME(6) can differ from event ticks by <1 us. Broaden SQL boundaries only; typed comparison remains exact.
        var args=new Dictionary<string,object>{["@group"]=f.GroupId,["@from"]=f.FromUtc.AddTicks(-10),["@to"]=f.ToUtc.AddTicks(10),
            ["@limit"]=take+1,["@maxPayload"]=MaxPayloadBytes};
        var conditions=new List<string>{"e.group_id=@group","e.occurred_utc>=@from","e.occurred_utc<@to"};
        void Where(string sql,string param,object? value){if(value!=null){conditions.Add(sql);args.Add(param,value);}}
        Where("e.category=@category","@category",f.Category?.ToString());
        Where("e.account_id=@account","@account",f.Account);
        Where("e.character_id=@character","@character",f.Character);
        Where("e.channel_id=@channel","@channel",f.Channel);
        Where("e.event_id=@event","@event",f.EventId?.ToString("D"));
        Where("e.correlation_id=@corr","@corr",f.Correlation?.ToString("D"));
        Where(Tx+"=@tx","@tx",f.Transaction?.ToString("D"));
        if(f.GroupId==0)conditions.Add("e.category IN ('Account','Auth')");
        if(cursor!=null)
        {
            conditions.Add("(e.occurred_utc<@cursorUtc OR (e.occurred_utc=@cursorUtc AND e.event_id<@cursorId))");
            args.Add("@cursorUtc",cursor.Utc);args.Add("@cursorId",cursor.EventId);
        }
        string columns="e.event_id,e.event_version,e.occurred_utc,e.category,e.event_kind,e.result,e.server_role,e.group_id,e.channel_id,e.zone_id,e.instance_id,e.run_id,e.account_id,e.character_id,e.correlation_id,e.payload_hash,e.ingested_utc,"+
            "CASE WHEN OCTET_LENGTH("+Payload+")<=@maxPayload THEN "+Payload+" ELSE NULL END";
        string join=numeric?" LEFT JOIN log_event_receipts r ON r.event_id=UNHEX(REPLACE(e.event_id,'-',''))":"";
        columns+=numeric?",r.log_id,CASE WHEN "+ReceiptMatch+" THEN 1 ELSE 0 END":",NULL,1";
        return new("SELECT "+columns+" FROM log_events e"+join+" WHERE "+string.Join(" AND ",conditions)+
            " ORDER BY e.occurred_utc DESC,e.event_id DESC LIMIT @limit",args);
    }
    internal static async Task<LiveResult> ReadLiveAsync(EventLogBrowserService.Target target,Filter filter,CancellationToken ct)
    {
        Validate(target,filter,SearchMode.Live);
#if GAMETOOL_MYSQL
        await using var db=await EventLogBrowserService.OpenReadOnlyAsync(target,ct).ConfigureAwait(false);
        await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,true,ct).ConfigureAwait(false);
        bool numeric=await EventLogBrowserService.HasNumericProjectionAsync(db,tx,target,ct).ConfigureAwait(false);
        var found=new Accumulator();int scanned=0,skipped=0;long bytes=0;bool limited=false,stop=false;
        Cursor? cursor=null;
        while(!stop&&scanned<MaxCandidates)
        {
            int take=Math.Min(PageSize,MaxCandidates-scanned),read=0;bool more=false;
            var query=Build(target,filter,numeric,cursor,take);
            using var cmd=new MySqlCommand(query.Sql,db,tx);
            foreach(var p in query.Args)cmd.Parameters.AddWithValue(p.Key,p.Value);
            using(var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while(await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    if(read>=take){more=true;break;}
                    read++;scanned++;
                    DateTime U(int index)=>DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);
                    long? N(int index)=>reader.IsDBNull(index)?null:reader.GetInt64(index);
                    Guid? G(int index)=>reader.IsDBNull(index)?null:Guid.Parse(reader.GetString(index));
                    string id=reader.GetString(0);cursor=new(U(2),id);
                    // If a ready receipt is missing/damaged, do not silently hide it via INNER JOIN.
                    if(numeric&&(reader.IsDBNull(18)||reader.GetInt32(19)!=1))
                        throw new InvalidDataException("LogDB receipt mismatch");
                    if(reader.IsDBNull(17)){skipped++;continue;}
                    string payload=reader.GetString(17);
                    bytes+=System.Text.Encoding.UTF8.GetByteCount(payload);
                    if(bytes>MaxPayloadBudget){limited=true;stop=true;break;}
                    var stored=new StoredEvent(Guid.Parse(id),reader.GetInt32(1),U(2),reader.GetString(3),reader.GetString(4),
                        reader.GetString(5),reader.GetString(6),reader.GetInt32(7),reader.GetInt32(8),reader.GetInt32(9),reader.GetInt32(10),
                        Guid.Parse(reader.GetString(11)),N(12),N(13),G(14),payload,(byte[])reader.GetValue(15),U(16),
                        reader.IsDBNull(18)?null:reader.GetUInt64(18));
                    var match=MatchStoredEvent(stored,filter);
                    if(match!=null)found.Add(match);
                }
            }
            if(!more||scanned>=MaxCandidates){limited|=more;break;}
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(found.Snapshot(),scanned,skipped,limited||found.Limited||skipped>0,numeric);
#else
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException("MySqlConnector 미포함 빌드");
#endif
    }

    // Injectable readers permit deterministic orchestration tests without a running MySQL server.
    internal static async Task<UnifiedResult> SearchAsync(EventLogBrowserService.Target target,Filter filter,SearchMode mode,
        string? root,IReadOnlyList<Entry> selection,CancellationToken ct,
        Func<CancellationToken,Task<LiveResult>>? liveReader=null,Func<CancellationToken,Task<Result>>? archiveReader=null,string? indexRoot=null)
    {
        Validate(target,filter,mode);
        bool wantsLive=mode!=SearchMode.Archive,wantsArchive=mode!=SearchMode.Live;
        if(wantsArchive&&(root==null||selection.Count is <1 or >MaxArchives))throw new ArgumentException("보관본을 선택하세요.");
        var merged=new Accumulator();var errors=new List<string>();
        Result? archives=null;LiveResult? live=null;
        // Live first: authoritative registered metadata wins if two matching rows disagree.
        if(wantsLive)
        {
            try {live=await (liveReader?.Invoke(ct)??ReadLiveAsync(target,filter,ct)).ConfigureAwait(false);}
            catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException))
            {ct.ThrowIfCancellationRequested();errors.Add("현재 LogDB 조회 실패: "+e.GetType().Name);}
            if(live!=null)foreach(var row in live.Rows)merged.Add(row);
        }
        ct.ThrowIfCancellationRequested();
        if(wantsArchive)
        {
            try {archives=await (archiveReader?.Invoke(ct)??LogArchiveSearch.SearchAsync(root!,selection,filter,ct,indexRoot)).ConfigureAwait(false);}
            catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException))
            {ct.ThrowIfCancellationRequested();errors.Add("아카이브 조회 실패: "+e.GetType().Name);}
            if(archives!=null){errors.AddRange(archives.Errors);foreach(var row in archives.Rows)merged.Add(row);}
        }
        ct.ThrowIfCancellationRequested();
        return new(merged.Snapshot(),archives?.Verified??0,wantsArchive?(archives?.Failed??selection.Count):0,wantsLive,live!=null,
            live?.Scanned??0,live?.Skipped??0,live?.Numeric??false,merged.Limited||(live?.Limited??false)||(archives?.Limited??false),errors.ToArray(),archives?.Index);
    }
}
