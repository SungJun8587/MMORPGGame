using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Core.EventLog;
using static Game.Tool.LogServerMonitorService;
using Target=Game.Tool.EventLogBrowserService.Target;

namespace Game.Tool;

// Hosted in the existing LogServer operations dialog. Heartbeats poll locally;
// database and filesystem reconciliation run only on explicit user action.
internal sealed class LogServerMonitorPanel : UserControl
{
    private readonly Func<string> config,plan,audit;
    private readonly DataGridView groups=Grid(),summary=Grid(),tables=Grid(),partitions=Grid(),files=Grid(),retention=Grid();
    private readonly Button reload=new(){Text="그룹 갱신",AutoSize=true},read=new(){Text="선택 그룹 DB 조회",AutoSize=true},
        cancel=new(){Text="조회 취소",AutoSize=true,Enabled=false};
    private readonly Button diagnostics=new(){Text="수집 지연·누락 진단",AutoSize=true};
    private readonly CheckBox compare=new(){Text="로컬 파일 대조",AutoSize=true};
    private readonly Label status=new(){Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true},
        detailStatus=new(){Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};
    private readonly System.Windows.Forms.Timer timer=new(){Interval=3000};
    private readonly Dictionary<int,CollectorHealthSnapshot> previous=new();
    private readonly Dictionary<int,double?> rates=new();
    private Target[] targets=Array.Empty<Target>();
    private CancellationTokenSource? reading,healthReading;
    private bool active,disposed,updating;
    private string previousPlan="",loadedConfig="";
    private readonly record struct Col(string Text,int Width);

    internal LogServerMonitorPanel(Func<string> config,Func<string> plan,Func<string> audit)
    {
        this.config=config;this.plan=plan;this.audit=audit;
        Dock=DockStyle.Fill;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5,Padding=new Padding(8)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,40));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,60));
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        actions.Controls.AddRange(new Control[]{reload,read,cancel,compare,diagnostics});
        layout.Controls.Add(actions,0,0);layout.Controls.Add(status,0,1);layout.Controls.Add(groups,0,2);
        layout.Controls.Add(detailStatus,0,3);
        var tabs=new TabControl{Dock=DockStyle.Fill};
        AddTab(tabs,"체크포인트",summary);AddTab(tabs,"DB 용량 (추정)",tables);
        AddTab(tabs,"파티션 (추정)",partitions);AddTab(tabs,"로컬 파일 대조",files);AddTab(tabs,"보존 정책 · 아카이브 후보",retention);
        layout.Controls.Add(tabs,0,4);Controls.Add(layout);
        Columns(groups,new("범위 / DB",175),new("수집 상태",155),new("초당 입력 줄",100),new("커밋 줄",110),new("커밋 MiB",105),
            new("배치",90),new("최근 검사 오류",100),new("최근 검사 UTC",155),new("최근 커밋 UTC",155),new("Heartbeat UTC",155));
        Columns(summary,new("항목",245),new("값",300));
        Columns(tables,new("테이블",250),new("추정 행 수",150),new("데이터+인덱스 MiB",180));
        Columns(partitions,new("테이블",250),new("파티션 수",100),new("마지막 경계 (미포함)",175),new("p_future 추정 행",145),new("추정 MiB",120));
        Columns(files,new("상대 경로 (표본)",560),new("파일 바이트",135),new("체크포인트 바이트",145),new("상태",160));
        Columns(retention,new("테이블 / 항목",250),new("파티션 / 정책",165),new("UTC 종료 (미포함)",160),new("추정 행 / 설정",150),new("상태",250));
        detailStatus.Text="선택 그룹 DB 조회를 실행하세요. DB 자동 반복 조회는 하지 않습니다.";
        reload.Click+=async(_,_)=>await ReloadAsync();
        read.Click+=async(_,_)=>await ReadAsync();
        cancel.Click+=(_,_)=>reading?.Cancel();
        diagnostics.Click+=(_,_)=>{using var dialog=new EventLogCollectionDiagnosticsDialog(targets,Selected,plan(),audit());dialog.ShowDialog(this);};
        timer.Tick+=async(_,_)=>{if(loadedConfig!=config())await ReloadAsync();else await RefreshHealthAsync();};
        groups.SelectionChanged+=(_,_)=>{if(!updating&&reading==null){ClearDetails();Buttons();}};
        Buttons();
    }
    internal bool Busy=>reading!=null;
    internal void SetActive(bool value)
    {
        active=value;
        if(!value){timer.Stop();healthReading?.Cancel();reading?.Cancel();return;}
        timer.Start();
        if(targets.Length==0||loadedConfig!=config())_ = ReloadAsync();else {ClearDetails();_ = RefreshHealthAsync();}
    }
    private static DataGridView Grid()=>new()
    {
        Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
        RowHeadersVisible=false,MultiSelect=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None
    };
    private static void AddTab(TabControl tabs,string label,Control control)
    {var page=new TabPage(label);page.Controls.Add(control);tabs.TabPages.Add(page);}
    private static void Columns(DataGridView grid,params Col[] columns)
    {
        foreach(var column in columns)grid.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=column.Text,Width=column.Width,SortMode=DataGridViewColumnSortMode.NotSortable});
    }
    private Target? Selected=>groups.SelectedRows.Count==1?groups.SelectedRows[0].Tag as Target:null;
    private static string N(decimal n)=>n.ToString("N0",CultureInfo.InvariantCulture);
    private static string MiB(decimal bytes)=>(bytes/1048576m).ToString("N2",CultureInfo.InvariantCulture);
    private static string Time(DateTimeOffset? t)=>t?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)??"—";
    private void ClearDetails()
    {
        foreach(var grid in new[]{summary,tables,partitions,files,retention})grid.Rows.Clear();
        detailStatus.Text="선택 그룹 DB 조회를 실행하세요.";
    }
    private void Buttons()
    {
        reload.Enabled=reading==null&&healthReading==null;
        read.Enabled=reading==null&&Selected!=null&&EventLogBrowserService.Supported;
        diagnostics.Enabled=reading==null&&targets.Any(t=>t.Enabled)&&EventLogBrowserService.Supported;
        cancel.Enabled=reading!=null;compare.Enabled=reading==null;groups.Enabled=reading==null;
    }
    private async Task ReloadAsync()
    {
        if(disposed||!active||reading!=null||healthReading!=null)return;
        var ct=new CancellationTokenSource();healthReading=ct;Buttons();
        try
        {
            string dir=config();
            var all=await Task.Run(()=>EventLogBrowserService.LoadTargetsFromConfig(dir),ct.Token);
            if(disposed||ct.IsCancellationRequested)return;
            targets=all.Take(128).ToArray();loadedConfig=dir;previous.Clear();rates.Clear();
            updating=true;
            try{groups.Rows.Clear();foreach(var target in targets){int i=groups.Rows.Add(target.ToString(),"조회 대기");groups.Rows[i].Tag=target;}}
            finally{updating=false;}
            ClearDetails();
            status.Text=$"그룹 {targets.Length}/{all.Length} · 상태 파일 3초 갱신{(all.Length>128?" · 최대 128개 표시":"")}";
        }
        catch(Exception ex)
        {
            if(!disposed&&!ct.IsCancellationRequested){targets=Array.Empty<Target>();groups.Rows.Clear();ClearDetails();status.Text="토폴로지 조회 실패: "+ex.GetType().Name;}
        }
        finally{healthReading=null;ct.Dispose();if(!disposed)Buttons();}
        if(active&&!disposed)await RefreshHealthAsync();
    }
    private async Task RefreshHealthAsync()
    {
        if(disposed||!active||healthReading!=null||targets.Length==0)return;
        // Even while an explicit DB query runs, heartbeat cells can update without changing selection.
        var ct=new CancellationTokenSource();healthReading=ct;Buttons();
        try
        {
            string path=plan();
            if(path!=previousPlan){previous.Clear();rates.Clear();previousPlan=path;}
            var captured=DateTimeOffset.UtcNow;
            var items=await Task.Run(()=>
            {
                var matches=MatchPlan(targets,path);
                return targets.Select(t=>
                {
                    ct.Token.ThrowIfCancellationRequested();
                    return !t.Enabled||matches.Contains(t.GroupId)?ReadHealth(t,path,captured):new Health(t,null,"계획 없음 / 대상 불일치",captured);
                }).ToArray();
            },ct.Token);
            if(disposed||ct.IsCancellationRequested)return;
            foreach(var item in items)
            {
                var row=groups.Rows.Cast<DataGridViewRow>().FirstOrDefault(r=>(r.Tag as Target)?.GroupId==item.Target.GroupId);
                if(row==null)continue;
                var s=item.Snapshot;double? rate=null;
                bool live=s!=null&&CollectorHealthContract.Fresh(s,item.ObservedUtc)&&s.Phase is not (CollectorHealthPhase.Stopped or CollectorHealthPhase.Faulted);
                if(s!=null&&live)
                {
                    if(previous.TryGetValue(item.Target.GroupId,out var p)&&p.RunId==s.RunId&&p.HeartbeatUtc==s.HeartbeatUtc)
                        rates.TryGetValue(item.Target.GroupId,out rate);
                    else rate=CollectorHealthContract.LinesPerSecond(previous.GetValueOrDefault(item.Target.GroupId),s,item.ObservedUtc);
                    previous[item.Target.GroupId]=s;rates[item.Target.GroupId]=rate;
                }
                else {previous.Remove(item.Target.GroupId);rates.Remove(item.Target.GroupId);}
                row.SetValues(item.Target.ToString(),item.Status,rate?.ToString("N1",CultureInfo.InvariantCulture)??"—",
                    s==null?"—":N(s.CommittedLines),s==null?"—":MiB(s.CommittedBytes),s==null?"—":N(s.CommittedBatches),
                    s==null?"—":N(s.LastScanFailures),Time(s?.LastScanUtc),Time(s?.LastCommitUtc),Time(s?.HeartbeatUtc));
                row.Cells[1].Style.ForeColor=item.Status.Contains("오류",StringComparison.Ordinal)||item.Status.Contains("장애",StringComparison.Ordinal)?Color.Firebrick:
                    live?Color.SeaGreen:SystemColors.GrayText;
            }
            status.Text=$"그룹 {targets.Length} · 로컬 상태 {Time(captured)} UTC · 처리량=커밋한 입력 줄/초(중복 포함), 실행 상태는 참고용";
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!disposed)
            {
                previous.Clear();rates.Clear();
                foreach(DataGridViewRow row in groups.Rows)
                {
                    if(row.Tag is Target t)row.SetValues(t.ToString(),"상태 미확인","—","—","—","—","—","—","—","—");
                    row.Cells[1].Style.ForeColor=SystemColors.GrayText;
                }
                status.Text="상태 갱신 실패: "+ex.GetType().Name;
            }
        }
        finally{healthReading=null;ct.Dispose();if(!disposed)Buttons();}
    }
    private async Task ReadAsync()
    {
        var target=Selected;if(target==null||reading!=null||disposed)return;
        string path=audit();bool local=compare.Checked;
        var ct=new CancellationTokenSource(TimeSpan.FromSeconds(45));reading=ct;ClearDetails();Buttons();
        detailStatus.Text=$"{target} · 읽기 전용 조회 중...";
        try
        {
            LogRetentionPolicy? policy=null;string policyStatus="정책 미확인";
            try
            {
                string policyPath=System.IO.Path.Combine(config(),"LogRetention.json");
                policy=await Task.Run(()=>LogRetentionPolicy.Load(policyPath),ct.Token);
                policyStatus=policy.Enabled?"아카이브 활성":"계획만 (아카이브 비활성)";
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex){policyStatus="정책 미확인: "+ex.GetType().Name;}
            var data=await ReadDetailsAsync(target,path,local,ct.Token,policy);
            if(disposed||ct.IsCancellationRequested)return;
            summary.Rows.Add("그룹 / DB",target.ToString());
            retention.Rows.Add("LogRetention.json",policyStatus,"","", "읽기 전용 미리보기 · CLI 검증 필요");
            if(policy!=null)
            {
                var rule=policy.ForGroup(target.GroupId);var today=DateOnly.FromDateTime(DateTime.UtcNow);
                retention.Rows.Add("골드",rule.GoldDays+"일",rule.GoldCutoff(today).ToString("yyyy-MM-dd"),"",target.GroupId==0?"Global DB 미지원":"UTC 경계");
                retention.Rows.Add("기타 상세",rule.OtherMonths+"개월",rule.OtherCutoff(today).ToString("yyyy-MM-dd"),"",target.GroupId==0?"Global DB 미지원":"UTC 월 경계");
                retention.Rows.Add("원본 JSONL",rule.AuditFileDays+"일",rule.FileCutoff(today).ToString("yyyy-MM-dd"),policy.AllowFileQuarantine?"격리 허용":"격리 차단","파일/체크포인트 해시 별도 확인");
                foreach(var c in data.Retention??Array.Empty<RetentionCandidate>())
                    retention.Rows.Add(c.Table,c.Partition,c.EndExclusive.ToString("yyyy-MM-dd"),c.EstimatedRows.HasValue?N(c.EstimatedRows.Value):"—","후보 · 삭제 불가");
            }
            summary.Rows.Add("숫자형 로그 상태",data.NumericState);
            summary.Rows.Add("체크포인트 파일 수",N(data.Checkpoints.Files));
            summary.Rows.Add("체크포인트 미완료 파일 수",N(data.Checkpoints.Incomplete));
            summary.Rows.Add("누적 입력 줄 (중복 포함)",N(data.Checkpoints.InputLines));
            summary.Rows.Add("체크포인트 남은 MiB",MiB(data.Checkpoints.RemainingBytes));
            summary.Rows.Add("최근 체크포인트 UTC",data.Checkpoints.LastUtc?.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)??"—");
            summary.Rows.Add("DB 데이터+인덱스 추정 MiB",MiB(data.Tables.Sum(x=>x.Bytes)));
            foreach(var t in data.Tables)tables.Rows.Add(t.Name,t.EstimatedRows.HasValue?N(t.EstimatedRows.Value):"—",MiB(t.Bytes));
            foreach(var p in data.Partitions)partitions.Rows.Add(p.Table,p.Count,p.LastBoundary,p.FutureRows.HasValue?N(p.FutureRows.Value):"—",MiB(p.Bytes));
            if(data.Scan!=null)
            {
                summary.Rows.Add("로컬 대조 범위",data.Scan.Status);
                summary.Rows.Add("관측된 파일 후보",data.Scan.Files.Length);
                summary.Rows.Add("후보 중 체크포인트 없음",data.Files.Count(f=>f.State=="체크포인트 없음"));
                summary.Rows.Add("후보 중 부분 수집",data.Files.Count(f=>f.State=="부분 수집 기록"));
                summary.Rows.Add("후보 중 길이/상태 불일치",data.Files.Count(f=>f.State=="길이/상태 불일치"));
                summary.Rows.Add("검사 제외 항목",data.Scan.Skipped);
                foreach(var f in data.Files)files.Rows.Add(f.Relative,N(f.Bytes),f.Offset.HasValue?N(f.Offset.Value):"—",f.State);
            }
            detailStatus.Text=$"{target} · {Time(data.CapturedUtc)} UTC · DB 메타데이터 추정치 · 로컬 대조는 경로/길이만 확인";
        }
        catch(OperationCanceledException){if(!disposed)detailStatus.Text="조회 취소 또는 45초 제한";}
        catch(Exception ex){if(!disposed)detailStatus.Text="조회 실패: "+ex.GetType().Name+" — 전용 읽기 계정·대상·권한 확인";}
        finally{reading=null;ct.Dispose();if(!disposed)Buttons();}
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing&&!disposed){disposed=true;active=false;timer.Stop();timer.Dispose();healthReading?.Cancel();reading?.Cancel();}
        base.Dispose(disposing);
    }
}
