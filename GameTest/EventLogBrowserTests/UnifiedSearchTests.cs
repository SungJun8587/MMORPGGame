using Core.EventLog;
using Game.Tool;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Core.EventLog.LogArchiveSearch;
using static Game.Tool.UnifiedEventLogService;

internal static class UnifiedSearchTests
{
    private static void Check(bool ok,string name)
    {if(!ok)throw new InvalidOperationException(name);Console.WriteLine("PASS: "+name);}
    private static void Reject(Action action,string name)
    {
        try{action();}
        catch(Exception e) when(e is ArgumentException or InvalidDataException){Check(true,name);return;}
        throw new InvalidOperationException(name);
    }
    internal static async Task Run()
    {
        var target=new EventLogBrowserService.Target(1,"log_group01","127.0.0.1",3306,"writer",true);
        var utc=new DateTime(2027,1,1,12,0,0,DateTimeKind.Utc);
        Guid id=Guid.NewGuid(),transaction=Guid.NewGuid(),correlation=Guid.NewGuid(),run=Guid.NewGuid();
        var f=new Filter(1,target.Database,utc.AddDays(-1),utc.AddDays(1),EventCategory.Gold,7,9,1,id,transaction,correlation,"MonsterDrop");
        var e=new EventEnvelope(2,new EventSource("ZoneServer",1,1,1,1,run),
            new ServiceEvent(id,new DateTimeOffset(utc),EventKind.CurrencyMovement,EventResult.Success,7,9,
            CorrelationId:correlation,Economy:new CurrencyMovement(transaction,1,CurrencyType.Gold,AssetOperation.Gain,AssetFlowType.Create,CurrencyReason.MonsterDrop,5,10,15)));
        byte[] raw=JsonSerializer.SerializeToUtf8Bytes(e,EventLogFormat.Json);
        string reordered=Encoding.UTF8.GetString(raw).Replace("\"Type\":\"Currency\",","").Replace("\"CurrencyType\":\"Gold\",","\"CurrencyType\":\"Gold\",\"Type\":\"Currency\",");
        var stored=new StoredEvent(id,2,utc,"Gold","CurrencyMovement","Success","ZoneServer",1,1,1,1,run,7,9,correlation,
            reordered,SHA256.HashData(raw),utc.AddSeconds(1),42UL);
        var live=MatchStoredEvent(stored,f);
        Check(live!=null&&live.LogId==42&&live.CreatedUtc==utc.AddSeconds(1)&&live.Preview.Contains("MonsterDrop"),"stored canonical JSON reorder, hash, receipt metadata and filters");
        Check(MatchStoredEvent(stored,f with {Keyword="missing"})==null,"literal keyword filter");
        Check(MatchStoredEvent(stored,f with {Transaction=Guid.NewGuid()})==null,"transaction filter");
        Reject(()=>MatchStoredEvent(stored with {GroupId=2},f),"cross-group stored row rejected");
        Reject(()=>MatchStoredEvent(stored with {PayloadHash=new byte[32]},f),"stored hash mismatch rejected");
        // All user values are parameters or local predicates; no OFFSET.
        var q=Build(target,f with {Keyword="' OR 1=1 --"},true,new Cursor(utc,id.ToString("D")));
        Check(q.Sql.Contains("LEFT JOIN log_event_receipts")&&q.Sql.Contains("e.event_id<@cursorId")&&!q.Sql.Contains("OFFSET")&&
            !q.Sql.Contains("' OR 1=1 --")&&Equals(q.Args["@group"],1)&&Equals(q.Args["@tx"],transaction.ToString("D"))&&
            Equals(q.Args["@limit"],PageSize+1)&&Equals(q.Args["@maxPayload"],MaxPayloadBytes),"keyset, limit, parameter, receipt SQL");
        Check(!Build(target,f,false).Sql.Contains("log_event_receipts"),"legacy DB query");
        Reject(()=>Build(target,f with {FromUtc=utc.AddDays(-32)},true),"live range limit");
        Reject(()=>Build(target with {GroupId=2},f,true),"target mismatch");
        Reject(()=>Build(target with {GroupId=0},f with {GroupId=0},true),"Global restriction");

        var original=live! with {Source="원본 JSONL",LogId=null,CreatedUtc=null};
        var partition=live! with {Source="DB 파티션"};
        Entry[] selected=[new("fixture",null,"test")];
        Task<LiveResult> Live(CancellationToken ct)=>Task.FromResult(new LiveResult([live!],1,0,false,true));
        Task<Result> Archive(CancellationToken ct)=>Task.FromResult(new Result([original,partition],1,0,false,[]));
        var combined=await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Combined,"fixture",selected,default,Live,Archive);
        Check(combined.LiveSucceeded&&combined.VerifiedArchives==1&&combined.Rows.Length==1&&combined.Rows[0].LogId==42&&
            combined.Rows[0].Source=="현재 LogDB + DB 파티션 + 원본 JSONL"&&!combined.Rows[0].Conflict,"three-way source dedup");
        var conflict=await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Combined,"fixture",selected,default,Live,
            _=>Task.FromResult(new Result([original with {Hash=new string('0',64)}],1,0,false,[])));
        Check(conflict.Rows[0].Conflict&&conflict.Rows[0].LogId==42,"conflict retains live identity");
        var metadataConflict=new Accumulator();metadataConflict.Add(live!);metadataConflict.Add(partition with {LogId=43});
        Check(metadataConflict.Snapshot()[0].Conflict,"receipt id conflict");
        var fallback=await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Combined,"fixture",selected,default,
            _=>Task.FromException<LiveResult>(new IOException("do not display connection details")),Archive);
        Check(!fallback.LiveSucceeded&&fallback.Rows.Length==1&&fallback.Errors.Length==1&&!fallback.Errors[0].Contains("connection details"),"live failure preserves verified archive and redacts message");
        var archiveFailure=await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Combined,"fixture",selected,default,Live,
            _=>Task.FromException<Result>(new IOException()));
        Check(archiveFailure.LiveSucceeded&&archiveFailure.FailedArchives==1&&archiveFailure.Rows.Length==1,"archive failure preserves live");
        var liveOnly=await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Live,null,[],default,Live);
        Check(liveOnly.Rows.Length==1&&liveOnly.VerifiedArchives==0,"live-only needs no archive");
        using var cts=new CancellationTokenSource();cts.Cancel();
        try{await UnifiedEventLogService.SearchAsync(target,f,SearchMode.Combined,"fixture",selected,cts.Token,Live,Archive);throw new InvalidOperationException("cancel not propagated");}
        catch(OperationCanceledException){Check(true,"cancellation not partial success");}
        var top=new Accumulator();
        for(int i=0;i<MaxResults+10;i++)top.Add(original with {EventId=Guid.NewGuid(),Utc=utc.AddSeconds(i)});
        Check(top.Limited&&top.Snapshot().Length==MaxResults&&top.Snapshot()[0].Utc==utc.AddSeconds(MaxResults+9)&&top.Snapshot()[^1].Utc==utc.AddSeconds(10),"bounded latest retention");
    }
}
