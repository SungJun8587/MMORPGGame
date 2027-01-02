using Game.Tool;
using Core.EventLog;
using static Game.Tool.EventLogBrowserService;

static void Check(bool pass,string name)
{
    if(!pass)throw new InvalidOperationException(name);
    Console.WriteLine("PASS: "+name);
}
static void Reject(Action action,string name)
{
    try {action();}catch(ArgumentException){Check(true,name);return;}
    Check(false,name);
}
var target=new Target(1,"log_group01","127.0.0.1",3306,"log_group01",true);
var end=new DateTime(2027,1,1,0,0,0,DateTimeKind.Utc);
var tx=Guid.NewGuid();
var f=new Filter(target,Mode.Events,end.AddDays(-1),end,1,2,3,EventCategory.Gold,
    "test' OR 1=1 --",tx,null,2,100);
var q=Build(f,null);
Check(!q.Sql.Contains(f.Reason)&&Equals(q.Args["@reason"],f.Reason)&&Equals(q.Args["@group"],1),"parameterized input and scope");
Check(q.Sql.Contains("e.category=@category")&&Equals(q.Args["@category"],"Gold")&&Equals(q.Args["@limit"],3),"category and lookahead");
var page=Build(f,new Cursor(end,"event",0));
Check(page.Sql.Contains("e.event_id<@cursorId")&&!page.Sql.Contains("OFFSET"),"keyset paging");
var linked=Build(f with {Mode=Mode.LinkedReasons,Category=null},new Cursor(end,"event",3));
Check(linked.Sql.Contains("a.action_index<@cursorAction")&&linked.Sql.Contains("g.before_hash=c.before_hash")&&
    linked.Sql.Contains("x.stage=1")&&linked.Sql.Contains("x.stage=2"),"exact v5 links and action cursor");
Reject(()=>Build(f with {FromUtc=end.AddDays(-32)},null),"reject excessive range");
Reject(()=>Build(f with {Target=target with {GroupId=0}},null),"reject global economic query");
Reject(()=>Build(f with {Mode=Mode.LinkedReasons,Category=null,Character=null,Transaction=null},null),"bound link query");
var row=new Row(new Cursor(end,"id",0),2,"Gold","CurrencyMovement","Success","1","2","3",tx.ToString(),"","MonsterReward",
    "",null,null,null,"","{\"Event\":{\"Economy\":{\"CurrencyType\":\"Gold\",\"Delta\":150,\"BalanceBefore\":100,\"BalanceAfter\":250}}}");
var result=Summarize(row,100);
Check(result.Before==100&&result.After==250&&result.Delta==150&&result.Review.Contains("증가량"),"review threshold and balance");
Check(Summarize(row with {Payload=row.Payload.Replace("250","251")},0).Review.Contains("산술"),"review arithmetic mismatch");
Check(FormatPayload("{\"사유\":\"획득\"}").Contains("획득"),"UTF-8 Korean JSON");
if(args.Length>0)
{
    var targets=LoadTargets(args[0]);
    Check(targets.Any(t=>t.GroupId==0)&&targets.Any(t=>t.GroupId==1),"real topology mapping");
}

// Dashboard query builder tests do not need a live DB.
var stat=new EconomyDashboardService.Request(target,end.AddDays(-1),end,EconomyDashboardService.Asset.RedDiamond,null,
    EconomyDashboardService.Bucket.Day,1,2,3,500,true);
var summary=EconomyDashboardService.Build(stat,EconomyDashboardService.Report.Overview);
Check(summary.Sql.Contains("gold_logs")&&summary.Sql.Contains("red_diamond_logs")&&summary.Sql.Contains("blue_diamond_logs")&&
    !summary.Sql.Contains("log_save_reason_evidence")&&summary.Sql.Contains("event_version=2"),"separate v2 overview");
var trend=EconomyDashboardService.Build(stat,EconomyDashboardService.Report.Trend);
Check(trend.Sql.Contains("red_diamond_logs")&&!trend.Sql.Contains("blue_diamond_logs")&&trend.Sql.Contains("currency_type=3"),"red diamond code");
var review=EconomyDashboardService.Build(stat,EconomyDashboardService.Report.Review);
Check(review.Sql.Contains("gain_rows>1")&&review.Sql.Contains("arithmetic_errors>0")&&Equals(review.Args["@threshold"],500L),"range-wide review");
var statsLinked=EconomyDashboardService.Build(stat,EconomyDashboardService.Report.Linked);
Check(statsLinked.Sql.Contains("x.stage=1")&&statsLinked.Sql.Contains("x.stage=2")&&statsLinked.Sql.Contains("NESTED PATH")&&
    Equals(statsLinked.Args["@asset"],3U),"exact linked currency filter");
var itemStat=stat with {Asset=EconomyDashboardService.Asset.Item,ItemId=99};
var itemTrend=EconomyDashboardService.Build(itemStat,EconomyDashboardService.Report.Trend);
Check(itemTrend.Sql.Contains("item_logs")&&Equals(itemTrend.Args["@item"],99U),"item isolated by ID");
Reject(()=>EconomyDashboardService.Build(itemStat with {ItemId=null},EconomyDashboardService.Report.Trend),"missing item");
Reject(()=>EconomyDashboardService.Build(stat with {Bucket=EconomyDashboardService.Bucket.Hour,FromUtc=end.AddDays(-8)},EconomyDashboardService.Report.Trend),"hour range bound");
Reject(()=>EconomyDashboardService.Build(stat with {Target=target with {GroupId=0}},EconomyDashboardService.Report.Overview),"no global economic aggregation");

// Advisory health validation and file metadata comparison, no actual DB connection.
var now=new DateTimeOffset(2027,1,1,0,0,20,TimeSpan.Zero);
var health=new CollectorHealthSnapshot(1,1,target.Database,Guid.NewGuid(),123,now.AddSeconds(-20),now.AddSeconds(-3),
    CollectorHealthPhase.Scanning,100,1000,2,now.AddSeconds(-4),null,0);
Check(CollectorHealthContract.Valid(health,1,target.Database,now),"health identity and UTC");
Check(!CollectorHealthContract.Valid(health,2,target.Database,now),"health cross-group rejected");
var nextHealth=health with {HeartbeatUtc=now,CommittedLines=160,LastCommitUtc=now};
Check(CollectorHealthContract.LinesPerSecond(health,nextHealth,now)==20,"observed line rate");
Check(CollectorHealthContract.LinesPerSecond(health,nextHealth with {RunId=Guid.NewGuid()},now)==null,"restart rate reset");
Check(!CollectorHealthContract.Fresh(health,now.AddSeconds(20)),"stale health");
Check(LogServerMonitorService.Classify(100,"abc",null,null,null,null)=="체크포인트 없음","untracked path");
Check(LogServerMonitorService.Classify(100,"abc","abc",100,20,false)=="부분 수집 기록","partial checkpoint");
Check(LogServerMonitorService.Classify(100,"abc","abc",100,100,true)=="수집 완료 기록","completed checkpoint");
Check(LogServerMonitorService.Classify(100,"abc","abc",99,99,true)=="길이/상태 불일치","immutable length conflict");

var monitorRoot=Path.Combine(Path.GetTempPath(),"log-monitor-test-"+Guid.NewGuid().ToString("N"));
try
{
    string stateDir=Path.Combine(monitorRoot,"RunState");Directory.CreateDirectory(stateDir);
    var planEntry=new {scope="Group01",enabled=true,log_database=target.Database,log_host=target.Host,log_port=target.Port,
        collector=new {GroupId=1,Scope="Group",ExpectedDatabase=target.Database,StopFile=Path.Combine(stateDir,"LogServer.Group01.stop")}};
    File.WriteAllText(Path.Combine(monitorRoot,"LogServer.Plan.json"),System.Text.Json.JsonSerializer.Serialize(new[]{planEntry}));
    Check(LogServerMonitorService.MatchPlan(new[]{target},monitorRoot).Contains(1),"selected plan matches endpoint");
    Check(!LogServerMonitorService.MatchPlan(new[]{target with {Host="other"}},monitorRoot).Contains(1),"different endpoint rejected");
    File.WriteAllText(Path.Combine(stateDir,"LogServer.Group01.health.json"),System.Text.Json.JsonSerializer.Serialize(nextHealth));
    Check(LogServerMonitorService.ReadHealth(target,monitorRoot,now).Snapshot?.RunId==health.RunId,"bounded snapshot read");
    Check(LogServerMonitorService.ReadHealth(target with {Database="other"},monitorRoot,now).Snapshot==null,"snapshot database mismatch rejected");
}
finally{Directory.Delete(monitorRoot,true);}

await UnifiedSearchTests.Run();

await EventLogStorageTests.Run();

await CollectionDiagnosticsTests.Run();
