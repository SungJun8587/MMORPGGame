using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>CFG10: source topology, scoped heartbeat and one supervisor. No independent process killing.</summary>
internal sealed class ServerTopologyDialog : Form
{
    private readonly string root;
    private ServerTopologyCatalog.Snapshot? current;
    private readonly DataGridView servers = Grid();
    private readonly DataGridView stores = Grid();
    private readonly TextBox editor = new() { Dock = DockStyle.Fill, Multiline = true, AcceptsTab = true, ScrollBars = ScrollBars.Both, WordWrap = false, MaxLength = 2 * 1024 * 1024 };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label monitorStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label summary = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button reload = Btn("설정 다시 읽기"), validate = Btn("서버 설정 검증"), start = Btn("통합 스택 시작"), stop = Btn("통합 스택 종료 요청"),
        heartbeat = Btn("Heartbeat 조회"), checkDraft = Btn("편집 내용 검사"), save = Btn("토폴로지 저장");
    private readonly Button readiness = Btn("DB·Redis 실검증");
    private readonly CheckBox auto = new() { Text = "TTL 자동 갱신", Checked = true, AutoSize = true, Margin = new Padding(6,8,3,0) };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 5000 };
    private CancellationTokenSource? query;
    private bool busy, loading, closed, dirty;
    private string? validatedFingerprint;
    private Process? supervisor;
    private static Button Btn(string text) => new() { Text = text, AutoSize = true, Height = 30 };
    private static DataGridView Grid() => new() { Dock=DockStyle.Fill, ReadOnly=true, AllowUserToAddRows=false, AllowUserToDeleteRows=false,
        AllowUserToResizeRows=false, RowHeadersVisible=false, AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode=DataGridViewSelectionMode.FullRowSelect, MultiSelect=false };
    private static FlowLayoutPanel Bar(params Control[] items)
    {
        var bar = new FlowLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(4), AutoScroll=true, WrapContents=false };
        bar.Controls.AddRange(items); return bar;
    }
    private static TabPage Page(string name, Control body) { var p = new TabPage(name); p.Controls.Add(body); return p; }

    internal ServerTopologyDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text="그룹·채널 서버 관리"; Width=1360; Height=785; MinimumSize=new Size(960,600); StartPosition=FormStartPosition.CenterParent;
        foreach (var name in new[] { "역할","그룹","채널","Gateway ID","Zone ID","설정","접속·연결 주소","DB 참조","Redis 참조","TTL 상태","PID","남은 TTL","갱신 시각" })
            servers.Columns.Add("c"+servers.Columns.Count,name);
        foreach (var name in new[] { "종류","설정 참조","서버 / 데이터베이스","사용 범위" }) stores.Columns.Add("c"+stores.Columns.Count,name);
        // The TTL results are applied by configuration row index; disable column
        // sorting so the status can never land on a different server.
        foreach(DataGridViewColumn col in servers.Columns) { col.SortMode=DataGridViewColumnSortMode.NotSortable; col.MinimumWidth=54; }
        servers.Columns[6].MinimumWidth=150; servers.Columns[9].MinimumWidth=110; servers.Columns[12].MinimumWidth=120;
        foreach (int n in new[] {1,2,3,4,5,10,11}) servers.Columns[n].FillWeight=55;
        servers.Columns[6].FillWeight=180; servers.Columns[9].FillWeight=135; servers.Columns[12].FillWeight=130;
        var editorLayout = new TableLayoutPanel { Dock=DockStyle.Fill, RowCount=2, ColumnCount=1 };
        editorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute,42)); editorLayout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        editorLayout.Controls.Add(Bar(checkDraft,save),0,0); editorLayout.Controls.Add(editor,0,1);
        var tabs = new TabControl { Dock=DockStyle.Fill };
        tabs.TabPages.Add(Page("서버 구성 및 TTL",servers)); tabs.TabPages.Add(Page("MySQL · Redis 참조",stores));
        tabs.TabPages.Add(Page("ServerTopology.json 편집",editorLayout)); tabs.TabPages.Add(Page("작업 결과",output));
        var layout = new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=1, RowCount=5, Padding=new Padding(10) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,44)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,30)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));
        layout.Controls.Add(Bar(reload,validate,readiness,start,stop,heartbeat,auto),0,0); layout.Controls.Add(summary,0,1);
        layout.Controls.Add(tabs,0,2); layout.Controls.Add(monitorStatus,0,3); layout.Controls.Add(status,0,4); Controls.Add(layout);
        ToolTheme.Apply(this);
        reload.Click += (_,_) => { if (ConfirmDiscard()) LoadConfig(); };
        editor.TextChanged += (_,_) => { if (!loading) { dirty=true; validatedFingerprint=null; UpdateButtons(); } };
        checkDraft.Click += (_,_) => CheckDraft();
        save.Click += (_,_) => SaveDraft();
        validate.Click += async (_,_) => await RunControlAsync(false);
        readiness.Click += async (_,_) => await RunReadinessAsync(tabs);
        stop.Click += async (_,_) => { if (MessageBox.Show(this,"현재 통합 감독자에게 순차 정상 종료 요청을 보내시겠습니까?","종료 요청",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes) await RunControlAsync(true); };
        start.Click += (_,_) => StartStack();
        heartbeat.Click += async (_,_) => await UpdateHeartbeat();
        timer.Tick += async (_,_) => { UpdateButtons(); if (auto.Checked) await UpdateHeartbeat(); };
        Shown += (_,_) => { LoadConfig(); timer.Start(); };
        FormClosing += (_,e) => { if (busy) { e.Cancel=true; return; } if (!ConfirmDiscard()) e.Cancel=true; };
        FormClosed += (_,_) => { closed=true; timer.Stop(); timer.Dispose(); query?.Cancel(); supervisor?.Dispose(); };
    }
    private bool ConfirmDiscard() => !dirty || MessageBox.Show(this,"저장하지 않은 토폴로지 변경을 버리시겠습니까?","확인",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
    private void UpdateButtons()
    {
        bool marker=File.Exists(ServerTopologyCatalog.Marker(root));
        bool own=false;
        if(supervisor!=null) { try { own=!supervisor.HasExited; } catch(InvalidOperationException) { } }
        bool available=current!=null && !busy;
        reload.Enabled=!busy && query==null;
        validate.Enabled=available && !dirty && !marker && !own;
        readiness.Enabled=available && !dirty && query==null;
        start.Enabled=available && !dirty && !marker && !own && current!.CanLaunch && validatedFingerprint==current.Fingerprint;
        stop.Enabled=!busy && marker;
        checkDraft.Enabled=available && dirty; save.Enabled=available && dirty && !marker && !own && query==null;
        heartbeat.Enabled=available && query==null;
        if(current!=null) summary.Text=$"구성: 그룹 {current.Rows.Where(r=>r.Group>0).Select(r=>r.Group).Distinct().Count()}개 / 활성 Gateway {current.Rows.Count(r=>r.Enabled&&r.Role=="gateway")}대 | {current.RuntimeReason} | {(marker?"실행/복구 기록 있음":own?"감독자 시작 중":"실행 기록 없음")}";
    }
    private void LoadConfig()
    {
        if(busy || query!=null) return;
        monitorStatus.Text=""; status.Text="";
        loading=true; current=null; validatedFingerprint=null; dirty=false; servers.Rows.Clear(); stores.Rows.Clear();
        try
        {
            current=ServerTopologyCatalog.Load(root);
            editor.Text=UnifiedSettingsService.EditorLineEndings(current.TopologyText);
            foreach(var r in current.Rows)
                servers.Rows.Add(r.Role,r.Group==0?"-":r.Group.ToString(),r.Channel==0?"-":r.Channel.ToString(),r.Gateway==0?"-":r.Gateway.ToString(),
                    r.Zone==0?"-":r.Zone.ToString(),r.Role=="patch"?"별도 실행":r.Enabled?"활성":"비활성",r.Endpoint,r.Database,r.Redis,
                    r.Key==null?"미연동":"조회 전","-","-","-");
            foreach(var s in current.Stores) stores.Rows.Add(s.Kind,s.Reference,s.Endpoint,s.Scope);
            timer.Interval=Math.Max(1000,current.Interval*1000);
            monitorStatus.Text=$"Global Redis {current.RedisHost}:{current.RedisPort}/{current.RedisDb} · TTL은 생존 신호이며 준비/저장 증명 아님";
        }
        catch(Exception ex) { editor.Clear(); status.Text="설정 읽기 실패: "+IncidentAnalysisService.Redact(ex.Message); summary.Text="설정 없음 또는 오류"; }
        finally { loading=false; UpdateButtons(); }
    }
    private void CheckDraft()
    {
        try { var draft=ServerTopologyCatalog.Preview(root,editor.Text); status.Text="구조 검사 통과: "+draft.RuntimeReason+" | 저장 후 서버 설정 검증 필요"; }
        catch(Exception ex) { status.Text="편집 오류: "+IncidentAnalysisService.Redact(ex.Message); }
    }
    private void SaveDraft()
    {
        if(current==null || busy || query!=null || !dirty) return;
        if(MessageBox.Show(this,"서버를 중지한 상태에서 ServerTopology.json만 저장합니다. 기존 파일은 백업됩니다. 계속하시겠습니까?","설정 저장",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
        try { var backup=ServerTopologyCatalog.SaveTopology(root,current,editor.Text); LoadConfig(); status.Text="저장 완료 · 백업: "+Path.GetFileName(backup)+" · 서버 설정 검증 필요"; }
        catch(Exception ex) { status.Text="저장 실패: "+IncidentAnalysisService.Redact(ex.Message); }
    }
    private async Task UpdateHeartbeat()
    {
        if(closed || busy || query!=null || current==null) return;
        var snap=current; var keys=snap.Rows.Where(r=>r.Key!=null).Select(r=>r.Key!).Distinct(StringComparer.Ordinal).ToList();
        if(!snap.HeartbeatEnabled) { monitorStatus.Text="Heartbeat 설정 비활성 (TTL 미확인)"; return; }
        var cts=new CancellationTokenSource(); query=cts; UpdateButtons();
        try
        {
            var opts=new ServerHeartbeatProbe.Options { Host=snap.RedisHost,Port=snap.RedisPort,Database=snap.RedisDb,TimeoutSeconds=5,
                WarningTtlSeconds=Math.Min(2,snap.Ttl-1),Keys=keys };
            var result=await ServerHeartbeatProbe.QueryTopologyAsync(opts,snap.RedisPasswordEnv,cts.Token);
            if(closed || !ReferenceEquals(current,snap)) return;
            for(int i=0;i<snap.Rows.Length;i++)
            {
                var target=snap.Rows[i]; if(target.Key==null || !result.Results.TryGetValue(target.Key,out var r)) continue;
                var row=servers.Rows[i]; string state=r.Status;
                bool matches = r.Role==target.Role && r.GroupId==target.Group.ToString(CultureInfo.InvariantCulture) &&
                    r.ChannelId==target.Channel.ToString(CultureInfo.InvariantCulture) && r.GatewayId==target.Gateway.ToString(CultureInfo.InvariantCulture) && r.LogicalInstance==target.Instance;
                if(r.LiveTtl) state=target.Role=="account" ? "공통 TTL (legacy 공유)" : matches ? r.Status : "TTL 있음 / 범위 미확인";
                if(!target.Enabled && r.LiveTtl) state="비활성 설정 / TTL 관측";
                row.Cells[9].Value=state; row.Cells[10].Value=r.Pid; row.Cells[11].Value=r.Ttl;
                row.Cells[12].Value=r.LastHeartbeat;
                row.Cells[9].Style.ForeColor=r.LiveTtl && matches && target.Enabled ? Color.DarkGreen : Color.DarkGoldenrod;
            }
            monitorStatus.Text=$"{DateTime.Now:HH:mm:ss} Global Redis 관측 완료 · 준비/프로세스 소유권 미확인";
        }
        catch(Exception ex)
        {
            if(!closed)
            {
                foreach(DataGridViewRow row in servers.Rows) { if((string?)row.Cells[0].Value=="patch") continue; row.Cells[9].Value="조회 실패 / 미확인"; row.Cells[9].Style.ForeColor=Color.DarkGoldenrod; row.Cells[10].Value="-"; row.Cells[11].Value="-"; row.Cells[12].Value="-"; }
                monitorStatus.Text="Redis 조회 실패: "+IncidentAnalysisService.Redact(ex is OperationCanceledException?"시간 초과":ex.Message);
            }
        }
        finally { query=null; cts.Dispose(); if(!closed) UpdateButtons(); }
    }
    private string PowerShell => Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
    private List<string> ControlArgs(bool stopping,string mode)
    {
        string script=ServerTopologyCatalog.Script(root,stopping?"Stop-TopologyStack.ps1":"Start-TopologyStack.ps1");
        if(!File.Exists(script)) throw new FileNotFoundException("GameTool 프로세스 관리 스크립트 없음",script);
        var args=new List<string>{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script};
        if(!stopping) args.AddRange(new[]{"-Mode",mode,"-ConfigDir",ServerTopologyCatalog.Config(root)});
        return args;
    }
    // Separate from launch validation: observations cannot grant production approval.
    private async Task RunReadinessAsync(TabControl tabs)
    {
        if(busy || dirty || current==null || query!=null) return;
        busy=true; UpdateButtons(); tabs.SelectedIndex=tabs.TabPages.Count-1;
        output.Text="DB·Redis 검증 중 (활성/비활성 그룹, 읽기 전용 및 격리 Pub/Sub 시험)...";
        try
        {
            string script=Path.Combine(root,"GameTool","Scripts","Server","Diagnostics","Test-TopologyReadiness.ps1");
            if(!File.Exists(script)) throw new FileNotFoundException("CFG18 검증 스크립트 없음");
            var args=new List<string>{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,
                "-ConfigDir",ServerTopologyCatalog.Config(root),"-All","-PubSub"};
            var result=await ToolExecutionService.RunAsync(PowerShell,args,root,CancellationToken.None);
            if(closed) return;
            output.Text=IncidentAnalysisService.Redact(result.StandardOutput+"\r\n"+result.StandardError);
            status.Text=result.ExitCode==0?"관측 항목 통과 · 다중 채널 운영 승인 아님":"검증 실패/미복구 항목 있음 · 작업 결과 확인";
        }
        catch(Exception ex) {status.Text="검증 실패: "+IncidentAnalysisService.Redact(ex.Message);}
        finally {busy=false;if(!closed) UpdateButtons();}
    }
    private async Task RunControlAsync(bool stopping)
    {
        if(busy || (!stopping && (current==null||dirty))) return;
        busy=true; if(!stopping) validatedFingerprint=null; UpdateButtons(); var snap=current;
        try
        {
            var result=await ToolExecutionService.RunAsync(PowerShell,ControlArgs(stopping,"Validate"),root,CancellationToken.None);
            if(closed) return;
            output.Text=IncidentAnalysisService.Redact(result.StandardOutput+"\r\n"+result.StandardError);
            if(!stopping && result.ExitCode==0 && snap!=null && !dirty && ServerTopologyCatalog.Load(root).Fingerprint==snap.Fingerprint) validatedFingerprint=snap.Fingerprint;
            status.Text=stopping ? (result.ExitCode==0?"종료 요청 처리됨 · 감독자 콘솔에서 정상 종료 확인":"종료 요청 실패 · 작업 결과 확인") :
                validatedFingerprint!=null?"서버 설정 검증 통과 (DB/Redis 연결 미검증)":"서버 설정 검증 실패 또는 설정 변경";
        }
        catch(Exception ex) { status.Text="작업 실패: "+IncidentAnalysisService.Redact(ex.Message); }
        finally { busy=false; if(!closed) UpdateButtons(); }
    }
    private void StartStack()
    {
        if(busy || dirty || current==null || !current.CanLaunch || validatedFingerprint!=current.Fingerprint) return;
        try
        {
            var fresh=ServerTopologyCatalog.Load(root);
            if(fresh.Fingerprint!=current.Fingerprint || File.Exists(ServerTopologyCatalog.Marker(root)) || ServerTopologyCatalog.HasLocalServerProcess())
                throw new InvalidOperationException("설정 또는 서버 상태 변경: 다시 확인하세요.");
            if(MessageBox.Show(this,"격리 개발용 Account → Gateway → Zone 스택을 한 콘솔에서 시작합니다. 기존 DB guard는 유지됩니다.","실행 확인",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            var psi=new ProcessStartInfo(PowerShell) { WorkingDirectory=root,UseShellExecute=true,WindowStyle=ProcessWindowStyle.Normal };
            foreach(string arg in ControlArgs(false,"Run")) psi.ArgumentList.Add(arg);
            supervisor?.Dispose(); supervisor=Process.Start(psi) ?? throw new InvalidOperationException("감독자 시작 실패");
            validatedFingerprint=null; status.Text="감독자 실행 요청됨 · 준비/저장 상태는 콘솔에서 확인"; UpdateButtons();
        }
        catch(Exception ex) { validatedFingerprint=null; status.Text="시작 실패: "+IncidentAnalysisService.Redact(ex.Message); UpdateButtons(); }
    }
}
