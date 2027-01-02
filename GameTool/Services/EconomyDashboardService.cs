using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using static Game.Tool.EventLogBrowserService;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

internal static class EconomyDashboardService
{
    internal enum Asset { Gold=1, BlueDiamond=2, RedDiamond=3, Item=4 }
    internal enum Bucket { Day, Hour }
    internal enum Report { Overview, Trend, Reasons, Linked, Characters, Review }
    internal sealed record Request(Target Target, DateTime FromUtc, DateTime ToUtc, Asset Asset, uint? ItemId,
        Bucket Bucket, long? Account, long? Character, int? Channel, long Threshold, bool IncludeLinked);
    internal sealed record Spec(Report Report,string Sql,Dictionary<string,object> Args,string[] Headers,int Limit);
    internal sealed record Table(Report Report,string[] Headers,string[][] Rows,bool Truncated);
    internal sealed record Result(Table[] Tables,bool LinkedAvailable,DateTime CapturedUtc,bool Numeric=false);
    private static readonly Asset[] Currencies={Asset.Gold,Asset.RedDiamond,Asset.BlueDiamond};
    internal static string Label(Asset asset)=>asset switch {Asset.Gold=>"골드",Asset.RedDiamond=>"레드다이아",Asset.BlueDiamond=>"블루다이아",Asset.Item=>"일반 아이템",_=>throw new ArgumentException("지원하지 않는 자산")};
    private static (string Table,string Category,int Code) Route(Asset asset)=>asset switch
    {
        Asset.Gold=>("gold_logs","Gold",200),Asset.RedDiamond=>("red_diamond_logs","RedDiamond",210),
        Asset.BlueDiamond=>("blue_diamond_logs","BlueDiamond",220),Asset.Item=>("item_logs","Item",400),
        _=>throw new ArgumentException("잘못된 자산")
    };
    internal static void Validate(Request r)
    {
        if(r.Target.GroupId<=0||!Enum.IsDefined(r.Asset)||!Enum.IsDefined(r.Bucket)||
            r.FromUtc.Kind!=DateTimeKind.Utc||r.ToUtc.Kind!=DateTimeKind.Utc||r.FromUtc>=r.ToUtc||
            r.ToUtc-r.FromUtc>TimeSpan.FromDays(r.Bucket==Bucket.Hour?7:31)||
            r.Account is <=0||r.Character is <=0||r.Channel is <=0||r.Threshold<0||
            (r.Asset==Asset.Item ? r.ItemId is null or 0 : r.ItemId!=null))
            throw new ArgumentException("그룹, 자산/아이템 ID, UTC 범위(일별 31일/시간별 7일)와 필터를 확인하세요.");
    }
    private static Dictionary<string,object> Parameters(Request r)
    {
        var p=new Dictionary<string,object>{{"@group",r.Target.GroupId},{"@from",r.FromUtc},{"@to",r.ToUtc}};
        if(r.Account.HasValue)p.Add("@account",r.Account.Value);
        if(r.Character.HasValue)p.Add("@character",r.Character.Value);
        if(r.Channel.HasValue)p.Add("@channel",r.Channel.Value);
        return p;
    }
    private static string Scope(Request r,string alias)
    {
        var clauses=new List<string>{$"{alias}.group_id=@group",$"{alias}.occurred_utc>=@from",$"{alias}.occurred_utc<@to"};
        if(r.Account.HasValue)clauses.Add($"{alias}.account_id=@account");
        if(r.Character.HasValue)clauses.Add($"{alias}.character_id=@character");
        if(r.Channel.HasValue)clauses.Add($"{alias}.channel_id=@channel");
        return string.Join(" AND ",clauses);
    }
    private const string Delta="CAST(p.delta AS DECIMAL(65,0))";
    private const string Gain="COALESCE(SUM(CASE WHEN p.delta>0 THEN "+Delta+" ELSE 0 END),0)";
    private const string Consume="COALESCE(SUM(CASE WHEN p.delta<0 THEN -"+Delta+" ELSE 0 END),0)";
    private const string Net="COALESCE(SUM("+Delta+"),0)";
    private const string Count="COUNT(*)";
    private const string TxCount="COUNT(DISTINCT p.transaction_id)";
    private static string From(Request r,Asset asset,bool numeric)
    {
        var route=Route(asset);
        string filter=asset==Asset.Item?"p.item_id=@item":$"p.currency_type={(int)asset}";
        // Only validated committed v2 projection rows; v1/v3/v4/v5 are never added to totals.
        string join=numeric
            ? $" FROM {route.Table}_numeric p JOIN log_event_receipts e ON e.log_id=p.log_id AND e.log_date=p.log_date AND e.group_id=p.group_id "
            : $" FROM {route.Table} p JOIN log_events e ON e.event_id=p.event_id AND e.group_id=p.group_id ";
        return join+
            "AND e.channel_id=p.channel_id AND e.account_id=p.account_id AND e.character_id <=> p.character_id "+
            "AND e.occurred_utc=p.occurred_utc WHERE "+Scope(r,"p")+(numeric?" AND p.log_date>=DATE(@from) AND p.log_date<=DATE(DATE_SUB(@to, INTERVAL 1 MICROSECOND))":"")+
            $" AND e.group_id=@group AND e.occurred_utc>=@from AND e.occurred_utc<@to AND e.event_version=2 AND e.result='Success' AND e.category='{route.Category}' AND p.category={route.Code} AND p.result=0 AND {filter}";
    }
    private static string Arithmetic(Asset asset)
    {
        string before=asset==Asset.Item?"p.quantity_before":"p.balance_before",after=asset==Asset.Item?"p.quantity_after":"p.balance_after";
        return $"COALESCE(SUM(CASE WHEN CAST({before} AS DECIMAL(65,0))+{Delta}<>CAST({after} AS DECIMAL(65,0)) OR {before}<0 OR {after}<0 THEN 1 ELSE 0 END),0)";
    }
    private static string FlowGain(AssetFlowType flow)=>$"COALESCE(SUM(CASE WHEN p.flow_type={(int)flow} AND p.delta>0 THEN {Delta} ELSE 0 END),0)";
    private static string FlowConsume(AssetFlowType flow)=>$"COALESCE(SUM(CASE WHEN p.flow_type={(int)flow} AND p.delta<0 THEN -{Delta} ELSE 0 END),0)";
    private static string FlowNet(AssetFlowType flow)=>$"COALESCE(SUM(CASE WHEN p.flow_type={(int)flow} THEN {Delta} ELSE 0 END),0)";
    internal static Spec Build(Request r,Report report,bool numeric=false)
    {
        Validate(r);
        var args=Parameters(r);
        if(r.Asset==Asset.Item&&report!=Report.Overview)args.Add("@item",r.ItemId!.Value);
        string from=From(r,r.Asset,numeric), sql; string[] headers; int limit;
        const string amounts=Gain+","+Consume+","+Net+","+Count+","+TxCount;
        switch(report)
        {
            case Report.Overview:
                string flows=string.Join(",",new[]{FlowGain(AssetFlowType.Create),FlowConsume(AssetFlowType.Destroy),
                        FlowGain(AssetFlowType.TransferIn),FlowConsume(AssetFlowType.TransferOut),FlowGain(AssetFlowType.Correction),FlowConsume(AssetFlowType.Correction),FlowNet(AssetFlowType.Correction)});
                sql=string.Join(" UNION ALL ",Currencies.Select(a=>$"SELECT '{Label(a)}',{amounts},{flows}"+From(r,a,numeric)));
                headers=new[]{"재화","증가","감소","순변동","이벤트","거래 ID 수","생성","소멸","이체 유입","이체 유출","정합 증가","정합 감소","정합 순변동"};limit=3; break;
            case Report.Trend:
                string bucket=r.Bucket==Bucket.Day?"DATE_FORMAT(p.occurred_utc,'%Y-%m-%d 00:00')":"DATE_FORMAT(p.occurred_utc,'%Y-%m-%d %H:00')";
                sql="SELECT "+bucket+" AS bucket,"+amounts+from+" GROUP BY bucket ORDER BY bucket LIMIT 170";
                headers=new[]{"UTC 구간 시작","증가","감소","순변동","이벤트","거래 ID 수"};limit=169;break;
            case Report.Reasons:
                sql="SELECT p.reason,p.flow_type,"+amounts+from+" GROUP BY p.reason,p.flow_type ORDER BY "+Gain+" DESC,p.reason,p.flow_type LIMIT 501";
                headers=new[]{"확정 사유","흐름","증가","감소","순변동","이벤트","거래 ID 수"};limit=500;break;
            case Report.Characters:
                sql="SELECT p.account_id,p.character_id,"+amounts+from+" GROUP BY p.account_id,p.character_id ORDER BY "+Gain+" DESC,p.account_id,p.character_id LIMIT 101";
                headers=new[]{"계정 ID","캐릭터 ID","증가","감소","순변동","이벤트","거래 ID 수"};limit=100;break;
            case Report.Review:
                args.Add("@threshold",r.Threshold);
                sql="SELECT "+(numeric?"BIN_TO_UUID(p.transaction_id,0)":"p.transaction_id")+",p.account_id,p.character_id,MIN(p.occurred_utc),"+Gain+","+Consume+","+Net+
                    ",COUNT(*),SUM(CASE WHEN p.delta>0 THEN 1 ELSE 0 END) AS gain_rows,"+Arithmetic(r.Asset)+" AS arithmetic_errors"+
                    from+" GROUP BY p.transaction_id,p.account_id,p.character_id HAVING gain_rows>1 OR arithmetic_errors>0 OR (@threshold>0 AND "+Gain+">=@threshold)"+
                    " ORDER BY arithmetic_errors DESC,"+Gain+" DESC,p.transaction_id,p.account_id,p.character_id LIMIT 201";
                headers=new[]{"TransactionId","계정 ID","캐릭터 ID","최초 UTC","증가 합계","감소 합계","순변동","이벤트","증가 기록 수","산술 불일치"};limit=200;break;
            case Report.Linked:
                // Evidence of matching saved actions, NOT extra money movements. Separate totals, never UNION into v2.
                string d="(CAST(a.after_amount AS DECIMAL(65,0))-CAST(a.before_amount AS DECIMAL(65,0)))";
                string kind=r.Asset==Asset.Item?"Item":"Currency";
                args.Add("@kind",kind);args.Add("@asset",r.Asset==Asset.Item?r.ItemId!.Value:(uint)r.Asset);
                // @item is not needed by the linked query.
                args.Remove("@item");
                sql="SELECT a.reason,COUNT(*),COUNT(DISTINCT a.correlation_id),COUNT(DISTINCT g.transaction_id),"+
                    $"COALESCE(SUM(CASE WHEN {d}>0 THEN {d} ELSE 0 END),0),COALESCE(SUM(CASE WHEN {d}<0 THEN -{d} ELSE 0 END),0),COALESCE(SUM({d}),0) "+
                    """
                    FROM log_save_reason_evidence c
                    JOIN log_save_reason_evidence g ON g.group_id=c.group_id AND g.character_id=c.character_id
                      AND g.ownership_epoch=c.ownership_epoch AND g.save_revision=c.save_revision
                      AND g.channel_id=c.channel_id AND g.base_revision=c.base_revision
                      AND g.stage=2 AND g.before_hash=c.before_hash AND g.after_hash=c.after_hash
                    JOIN log_events ce ON ce.event_id=c.event_id
                    JOIN log_events e ON e.event_id=g.event_id
                    CROSS JOIN JSON_TABLE(ce.payload,'$.Event.SaveReason.Actions[*]' COLUMNS(
                      correlation_id CHAR(36) PATH '$.CorrelationId', reason VARCHAR(40) PATH '$.Reason',
                      NESTED PATH '$.Assets[*]' COLUMNS(
                        asset_kind VARCHAR(16) PATH '$.Kind',asset_id BIGINT UNSIGNED PATH '$.Id',
                        before_amount BIGINT UNSIGNED PATH '$.Before',after_amount BIGINT UNSIGNED PATH '$.After')
                    )) a
                    WHERE c.stage=1 AND c.group_id=@group AND e.character_id=g.character_id AND e.channel_id=g.channel_id
                    AND ce.group_id=c.group_id AND ce.character_id=c.character_id AND ce.channel_id=c.channel_id
                    AND e.event_version=5 AND e.event_kind='SaveReasonCommitted' AND e.result='Success'
                    AND ce.event_version=5 AND ce.event_kind='SaveReasonCandidate'
                    AND JSON_EXTRACT(ce.payload,'$.Event.SaveReason.Before')=JSON_EXTRACT(e.payload,'$.Event.SaveReason.Before')
                    AND JSON_EXTRACT(ce.payload,'$.Event.SaveReason.After')=JSON_EXTRACT(e.payload,'$.Event.SaveReason.After')
                    AND NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=c.group_id AND x.character_id=c.character_id AND x.ownership_epoch=c.ownership_epoch AND x.save_revision=c.save_revision AND x.stage=1 AND x.event_id<>c.event_id)
                    AND NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=g.group_id AND x.character_id=g.character_id AND x.ownership_epoch=g.ownership_epoch AND x.save_revision=g.save_revision AND x.stage=2 AND x.event_id<>g.event_id)
                    AND a.asset_kind=@kind AND a.asset_id=@asset AND
                    """+" "+Scope(r,"e")+" GROUP BY a.reason ORDER BY a.reason LIMIT 501";
                headers=new[]{"관측 콘텐츠 사유","변화 건수","행동 ID 수","확정 저장 거래 수","관측 증가","관측 감소","관측 순변동"};limit=500;break;
            default:throw new ArgumentException("잘못된 보고서");
        }
        return new(report,sql,args,headers,limit);
    }
    internal static async Task<Result> ReadAsync(Request r,CancellationToken token)
    {
        Validate(r);
#if GAMETOOL_MYSQL
        await using var db=await OpenReadOnlyAsync(r.Target,token).ConfigureAwait(false);
        await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,true,token).ConfigureAwait(false);
        bool numeric=await HasNumericProjectionAsync(db,tx,r.Target,token).ConfigureAwait(false);
        DateTime captured=DateTime.UtcNow;
        bool linkedAvailable=false;
        if(r.IncludeLinked)
        {
            using var exists=new MySqlCommand("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='log_save_reason_evidence' AND table_type='BASE TABLE'",db,tx);
            linkedAvailable=Convert.ToInt64(await exists.ExecuteScalarAsync(token).ConfigureAwait(false),CultureInfo.InvariantCulture)==1;
        }
        var tables=new List<Table>();
        foreach(var report in Enum.GetValues<Report>())
        {
            token.ThrowIfCancellationRequested();
            if(report==Report.Linked&&!linkedAvailable)continue;
            var spec=Build(r,report,numeric);
            using var cmd=new MySqlCommand(spec.Sql,db,tx);
            foreach(var p in spec.Args)cmd.Parameters.AddWithValue(p.Key,p.Value);
            using var reader=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var rows=new List<string[]>();
            while(await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string[] values=new string[reader.FieldCount];
                for(int i=0;i<values.Length;i++)values[i]=reader.IsDBNull(i)?"":Convert.ToString(reader.GetValue(i),CultureInfo.InvariantCulture)??"";
                if(report==Report.Reasons)
                {
                    if(ushort.TryParse(values[0],out var reason))values[0]=r.Asset==Asset.Item?((ItemReason)reason).ToString():((CurrencyReason)reason).ToString();
                    if(byte.TryParse(values[1],out var flow))values[1]=((AssetFlowType)flow).ToString();
                }
                rows.Add(values);
            }
            bool truncated=rows.Count>spec.Limit;if(truncated)rows.RemoveRange(spec.Limit,rows.Count-spec.Limit);
            tables.Add(new(report,spec.Headers,rows.ToArray(),truncated));
        }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(tables.ToArray(),linkedAvailable,captured,numeric);
#else
        await Task.CompletedTask;
        throw new NotSupportedException("MySqlConnector 미포함 빌드");
#endif
    }
}
