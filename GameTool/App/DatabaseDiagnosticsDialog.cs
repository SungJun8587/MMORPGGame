using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class DatabaseDiagnosticsDialog : Form
{
    private readonly string root;
    private readonly TextBox mysqlHost=new(){Text="127.0.0.1"},mysqlUser=new(),mysqlPassword=new(){UseSystemPasswordChar=true},mysqlDb=new();
    private readonly NumericUpDown mysqlPort=new(){Minimum=1,Maximum=65535,Value=3306,Width=110};
    private readonly ComboBox tls=new(){DropDownStyle=ComboBoxStyle.DropDownList};
    private readonly TextBox redisHost=new(){Text="127.0.0.1"};
    private readonly NumericUpDown redisPort=new(){Minimum=1,Maximum=65535,Value=6379,Width=110},redisDb=new(){Minimum=0,Maximum=int.MaxValue,Width=110};
    private readonly NumericUpDown redisTimeout=new(){Minimum=1,Maximum=30,Value=4,Width=110};
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly DataGridView mysqlGrid=Grid(),redisGrid=Grid();
    private readonly Button mysqlTcp=ButtonOf("TCP 점검"),mysqlQuery=ButtonOf("인증·상태 조회"),redisTcp=ButtonOf("TCP 점검"),redisQuery=ButtonOf("Redis 상태 조회"),reload=ButtonOf("Redis 설정 다시 읽기"),heartbeat=ButtonOf("Heartbeat 상세"),cancel=ButtonOf("취소"),export=ButtonOf("결과 JSON 저장");
    private readonly Button provisionPlan=ButtonOf("DB 구축 계획"), provisionValidate=ButtonOf("통합 스키마 검증");
    private readonly Button provisionStatus=ButtonOf("DB 버전 상태"), provisionHistory=ButtonOf("마이그레이션 이력");
    private readonly Button logdb=ButtonOf("LogDB 통합 관리");
    private readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    private DatabaseDiagnostics.Row[] myRows=Array.Empty<DatabaseDiagnostics.Row>(),redisRows=Array.Empty<DatabaseDiagnostics.Row>();
    private CancellationTokenSource? active;
    private static Button ButtonOf(string text)=>new(){Text=text,AutoSize=true,Height=32};
    private static DataGridView Grid()
    {
        var g=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
        g.Columns.Add("group","구분");g.Columns.Add("metric","지표");g.Columns.Add("state","상태");g.Columns.Add("value","관측값");
        g.Columns[0].FillWeight=23;g.Columns[1].FillWeight=35;g.Columns[2].FillWeight=17;g.Columns[3].FillWeight=60;return g;
    }
    internal DatabaseDiagnosticsDialog(string repositoryRoot)
    {
        root=Path.GetFullPath(repositoryRoot);
        Text="MySQL · Redis 관리 센터 (읽기 전용)";Size=new Size(1120,740);MinimumSize=new Size(800,570);StartPosition=FormStartPosition.CenterParent;AutoScaleMode=AutoScaleMode.Dpi;
        tls.Items.AddRange(new object[]{"Required","VerifyFull","None"});tls.SelectedIndex=0;
        var outer=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=4};
        outer.RowStyles.Add(new RowStyle(SizeType.Absolute,48));outer.RowStyles.Add(new RowStyle(SizeType.Percent,100));outer.RowStyles.Add(new RowStyle(SizeType.Absolute,44));outer.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        outer.Controls.Add(new Label{Dock=DockStyle.Fill,Text="읽기 전용 진단 · SQL은 허용된 고정 명령만 사용 · 비밀번호는 현재 창에서만 사용하며 저장하지 않습니다.\r\nMySQL 원격 연결은 VerifyFull TLS 필요. Redis INFO는 로컬 loopback만 허용."},0,0);
        outer.Controls.Add(tabs,0,1);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false,AutoScroll=true};
        actions.Controls.Add(cancel);actions.Controls.Add(export);actions.Controls.Add(provisionValidate);actions.Controls.Add(provisionPlan);actions.Controls.Add(provisionStatus);actions.Controls.Add(provisionHistory);actions.Controls.Add(logdb);outer.Controls.Add(actions,0,2);outer.Controls.Add(status,0,3);Controls.Add(outer);
        void Page(string name,DataGridView grid,(string Label,Control Input)[] fields,Control[] buttons,string hint)
        {
            var page=new TabPage(name);var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(8)};
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,Math.Max(38,((fields.Length+1)/2)*38)));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,38));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            var form=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=4,RowCount=(fields.Length+1)/2};
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,90));form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,100));form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,50));
            for(int i=0;i<fields.Length;i++)
            {
                int row=i/2,col=(i%2)*2;
                if(i%2==0)form.RowStyles.Add(new RowStyle(SizeType.Absolute,38));
                form.Controls.Add(new Label{Text=fields[i].Label,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},col,row);
                fields[i].Input.Anchor=AnchorStyles.Left|AnchorStyles.Right;form.Controls.Add(fields[i].Input,col+1,row);
            }
            layout.Controls.Add(form,0,0);layout.Controls.Add(new Label{Text=hint,Dock=DockStyle.Fill,AutoEllipsis=true},0,1);
            var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};bar.Controls.AddRange(buttons);layout.Controls.Add(bar,0,2);layout.Controls.Add(grid,0,3);page.Controls.Add(layout);tabs.TabPages.Add(page);
        }
        Page("MySQL",mysqlGrid,new (string Label,Control Input)[]{("호스트",(Control)mysqlHost),("포트",mysqlPort),("사용자",mysqlUser),("비밀번호",mysqlPassword),("DB (선택)",mysqlDb),("TLS",tls)},
            new Control[]{mysqlTcp,mysqlQuery},DatabaseDiagnostics.MySqlAvailable?"Required/None은 로컬 전용 (None은 암호화 없음). VerifyFull은 인증서 검증. 최소 권한 계정 사용 권장.":"MySqlConnector 미포함 빌드: TCP만 지원. SharedPackages.props 또는 SkipMySql 설정 확인.");
        Page("Redis",redisGrid,new (string Label,Control Input)[]{("호스트",(Control)redisHost),("포트",redisPort),("DB",redisDb),("제한 시간(초)",redisTimeout)},
            new Control[]{redisTcp,redisQuery,reload,heartbeat},"설정 파일의 호스트/포트/DB를 읽습니다. 입력 변경은 이번 창에만 적용. 인증은 GAMETOOL_REDIS_PASSWORD 환경 변수 사용.");
        ToolTheme.Apply(this);LoadRedis();
        mysqlTcp.Click+=async(_,_)=>{string h=mysqlHost.Text.Trim();int p=(int)mysqlPort.Value;await RunAsync(true,async token=>new[]{await DatabaseDiagnostics.TcpAsync("MySQL",h,p,token)});};
        mysqlQuery.Click+=async(_,_)=>{
            var options=new DatabaseDiagnostics.MySqlOptions(mysqlHost.Text.Trim(),(int)mysqlPort.Value,mysqlUser.Text.Trim(),mysqlPassword.Text,mysqlDb.Text.Trim(),tls.Text);
            if(options.TlsMode=="None"&&MessageBox.Show(this,"로컬 연결이라도 암호화하지 않습니다. 계속할까요?","TLS 확인",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
            await RunAsync(true,token=>DatabaseDiagnostics.QueryMySqlAsync(options,token));
        };
        redisTcp.Click+=async(_,_)=>{string h=redisHost.Text.Trim();int p=(int)redisPort.Value;await RunAsync(false,async token=>new[]{await DatabaseDiagnostics.TcpAsync("Redis",h,p,token)});};
        redisQuery.Click+=async(_,_)=>{string h=redisHost.Text.Trim();int p=(int)redisPort.Value,d=(int)redisDb.Value,t=(int)redisTimeout.Value;await RunAsync(false,token=>ServerHeartbeatProbe.QueryDiagnosticsAsync(h,p,d,t,token));};
        reload.Click+=(_,_)=>LoadRedis();
        heartbeat.Click+=(_,_)=>{if(active!=null)return;try{using var d=new RedisHeartbeatMonitorDialog(root);d.ShowDialog(this);}catch(Exception ex){MessageBox.Show(this,IncidentAnalysisService.Redact(ex.Message));}};
        provisionPlan.Click+=async(_,_)=>await RunProvisioningAsync("Plan");
        provisionValidate.Click+=async(_,_)=>await RunProvisioningAsync("Validate");
        provisionStatus.Click+=async(_,_)=>await RunProvisioningAsync("Status");
        provisionHistory.Click+=async(_,_)=>await RunProvisioningAsync("History");
        logdb.Click+=(_,_)=>{if(active!=null)return;try{using var dialog=new LogDbAdministrationDialog(root);dialog.ShowDialog(this);}catch(Exception e){status.Text="LogDB 관리 실패: "+e.GetType().Name;}};
        cancel.Click+=(_,_)=>active?.Cancel();export.Click+=(_,_)=>Export();tabs.SelectedIndexChanged+=(_,_)=>UpdateButtons();
        FormClosing+=(_,e)=>{if(active!=null){e.Cancel=true;active.Cancel();status.Text="취소 완료 후 닫아 주세요.";}else mysqlPassword.Clear();};
        UpdateButtons();
    }
    private void LoadRedis()
    {
        try
        {
            var options=ServerHeartbeatProbe.Load(root);redisHost.Text=options.Host;redisPort.Value=options.Port;redisDb.Value=options.Database;redisTimeout.Value=options.TimeoutSeconds;
            status.Text="Redis 설정: "+ServerHeartbeatProbe.SettingsPath(root)+" | 현재 포트 "+options.Port+" (저장하지 않음)";
        }
        catch(Exception ex){status.Text="Redis 설정 읽기 실패 — 기본값 확인: "+IncidentAnalysisService.Redact(ex.Message);}
    }
    private void UpdateButtons()
    {
        bool idle=active==null;
        mysqlTcp.Enabled=redisTcp.Enabled=redisQuery.Enabled=reload.Enabled=heartbeat.Enabled=idle;
        provisionPlan.Enabled=provisionValidate.Enabled=provisionStatus.Enabled=provisionHistory.Enabled=logdb.Enabled=idle;
        mysqlQuery.Enabled=idle&&DatabaseDiagnostics.MySqlAvailable;
        foreach(Control c in new Control[]{mysqlHost,mysqlPort,mysqlUser,mysqlPassword,mysqlDb,tls,redisHost,redisPort,redisDb,redisTimeout})c.Enabled=idle;
        cancel.Enabled=!idle;export.Enabled=idle&&(tabs.SelectedIndex==0?myRows.Length:redisRows.Length)>0;
    }
    private async Task RunAsync(bool mysql,Func<CancellationToken,Task<DatabaseDiagnostics.Row[]>> query)
    {
        if(active!=null)return;active=new CancellationTokenSource();var grid=mysql?mysqlGrid:redisGrid;
        if(mysql)myRows=Array.Empty<DatabaseDiagnostics.Row>();else redisRows=Array.Empty<DatabaseDiagnostics.Row>();grid.Rows.Clear();UpdateButtons();status.Text="조회 중…";
        try
        {
            var result=await query(active.Token);
            if(mysql)myRows=result;else redisRows=result;
            foreach(var row in result)grid.Rows.Add(row.Group,row.Metric,row.State,row.Value);
            status.Text=$"{DateTime.Now:HH:mm:ss} | 결과 {result.Length}개 · 조회 불가 {result.Count(r=>r.State=="조회 불가")}개 (운영 준비 상태 미판정)";
        }
        catch(OperationCanceledException){status.Text=active.IsCancellationRequested?"조회 취소됨":"응답 시간 초과";}
        catch(Exception ex){status.Text="조회 실패: "+(mysql?"연결/설정/TLS 오류 ("+ex.GetType().Name+")":IncidentAnalysisService.Redact(ex.Message));}
        finally{active.Dispose();active=null;UpdateButtons();}
    }
    private async Task RunProvisioningAsync(string mode)
    {
        if(active!=null)return;
        active=new CancellationTokenSource();UpdateButtons();status.Text="DatabaseMigrator 조회 실행 중…";
        try
        {
            string script=Path.Combine(root,"GameTool","Scripts","Server","Database","Invoke-DatabaseManager.ps1");
            string ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
            if(!File.Exists(script))throw new FileNotFoundException();
            if(!File.Exists(Path.Combine(root,"DatabaseMigrator","Bin","Release","DatabaseMigrator.dll")))
            { status.Text="DatabaseMigrator Release 빌드 필요 — Build-DatabaseMigrator.bat 실행"; return; }
            var result=await ToolExecutionService.RunAsync(ps,new[]{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,"-Mode",mode},root,active.Token);
            using var dialog=new Form{Text="통합 DB "+mode,Width=900,Height=570,StartPosition=FormStartPosition.CenterParent};
            dialog.Controls.Add(new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,
                WordWrap=false,Text=IncidentAnalysisService.Redact(result.StandardOutput+"\r\n"+result.StandardError)});
            ToolTheme.Apply(dialog);dialog.ShowDialog(this);
            status.Text=result.ExitCode==0?"검사 완료 · 운영 승인 아님":"검사 실패 · 설정/스키마 확인";
        }
        catch(OperationCanceledException){status.Text="검사 취소";}
        catch(Exception ex){status.Text="검사 실패: "+ex.GetType().Name;}
        finally{active.Dispose();active=null;UpdateButtons();}
    }
    private void Export()
    {
        var data=tabs.SelectedIndex==0?myRows:redisRows;
        if(data.Length==0)return;
        using var picker=new SaveFileDialog{Filter="JSON (*.json)|*.json",FileName=tabs.SelectedIndex==0?"MySql-Diagnostics.json":"Redis-Diagnostics.json"};
        if(picker.ShowDialog(this)!=DialogResult.OK)return;
        try{File.WriteAllText(picker.FileName,JsonSerializer.Serialize(new{ExportedUtc=DateTimeOffset.UtcNow,Rows=data},new JsonSerializerOptions{WriteIndented=true}));}catch(Exception ex){MessageBox.Show(this,ex.Message);}
    }
}
