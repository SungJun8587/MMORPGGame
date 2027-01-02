using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LogDbAdministrationDialog : Form
{
    private readonly string root;
    private readonly ComboBox groups=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=230};
    private readonly TextBox output=new(){Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,WordWrap=false,ScrollBars=ScrollBars.Both};
    private readonly FlowLayoutPanel actions=new(){Dock=DockStyle.Fill,WrapContents=true,AutoScroll=true};
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true};
    private readonly Button cancel=new(){Text="취소",Enabled=false,AutoSize=true};
    private readonly CheckBox offline=new(){Text="모든 로컬·원격 writer 중지 및 백업 확인",AutoSize=true};
    private CancellationTokenSource? running;
    private sealed record Group(int Id,string Name){public override string ToString()=>Name;}
    internal LogDbAdministrationDialog(string repositoryRoot)
    {
        root=Path.GetFullPath(repositoryRoot);
        Text="DatabaseMigrator · LogDB 관리";Size=new Size(1150,700);MinimumSize=new Size(850,520);StartPosition=FormStartPosition.CenterParent;
        foreach(var target in EventLogBrowserService.LoadTargets(root))
            groups.Items.Add(new Group(target.GroupId, target.Database));
        groups.SelectedIndex=0;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,92));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,35));
        var top=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};top.Controls.AddRange(new Control[]{groups,offline,cancel});
        layout.Controls.Add(top,0,0);layout.Controls.Add(actions,0,1);layout.Controls.Add(output,0,2);layout.Controls.Add(status,0,3);Controls.Add(layout);
        Add("전체 LogDB 상태",()=>Execute("--logdb-status-all",false,false));
        Add("선택 그룹 상태",()=>Execute("--logdb-status",true,false));
        Add("마이그레이션 이력",()=>Execute("--logdb-history",true,false));
        Add("계정 권한 검증",()=>Execute("--logdb-check-users",true,false));
        Add("백업 이력",()=>Pick("--logdb-backup-history",false,"백업 루트"));
        Add("백업 무결성 검사",()=>Pick("--logdb-verify-backup",false,"백업 폴더"));
        Add("백업 생성",()=>Pick("--logdb-backup",true,"백업 루트"));
        Add("빈 LogDB 복원",()=>Pick("--logdb-restore",true,"검증할 백업 폴더"));
        Add("신규 writer 계정",()=>CreateUser("writer"));
        Add("신규 reader 계정",()=>CreateUser("reader"));
        cancel.Click+=(_,_)=>running?.Cancel();
        FormClosing+=(_,e)=>{if(running!=null){e.Cancel=true;running.Cancel();status.Text="취소 처리 중…";}};
        status.Text="환경 변수의 전용 DB 계정 사용 · 쓰기 명령은 명시적 오프라인 확인 필요";
        ToolTheme.Apply(this);
    }
    private void Add(string label,Func<Task> action)
    {var b=new Button{Text=label,AutoSize=true,Height=32};b.Click+=async(_,_)=>{try{await action();}catch(Exception e){status.Text="실행 실패: "+e.GetType().Name;}};actions.Controls.Add(b);}
    private async Task Pick(string cmd,bool write,string description)
    {
        if(running!=null)return;
        using var d=new FolderBrowserDialog{Description=description,ShowNewFolderButton=cmd=="--logdb-backup"};
        if(d.ShowDialog(this)==DialogResult.OK)await Execute(cmd,true,write,d.SelectedPath);
    }
    private async Task CreateUser(string role)
    {
        if(running!=null)return;
        using var d=new Form{Text="신규 "+role+" 계정",Size=new Size(460,170),StartPosition=FormStartPosition.CenterParent};
        var host=new TextBox{Dock=DockStyle.Top,Text="localhost"};
        var b=new Button{Text="확인",Dock=DockStyle.Bottom,DialogResult=DialogResult.OK};
        d.Controls.Add(host);d.Controls.Add(new Label{Text="MySQL 계정 Host (정확한 호스트, 와일드카드 불가)",Dock=DockStyle.Top,Height=30});d.Controls.Add(b);d.AcceptButton=b;ToolTheme.Apply(d);
        if(d.ShowDialog(this)==DialogResult.OK)await Execute("--logdb-create-user",true,true,role,host.Text.Trim());
    }
    private async Task Execute(string command,bool group,bool write,params string[] extra)
    {
        if(running!=null)return;
        if(write&&(!offline.Checked||MessageBox.Show(this,"선택 그룹의 오프라인 작업을 진행합니다. 복원은 기존 빈 DB에서만 가능하며 실패 시 수동 검토가 필요합니다. 진행할까요?",Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes))return;
        string dll=Path.Combine(root,"DatabaseMigrator","Bin","Release","DatabaseMigrator.dll");
        if(!File.Exists(dll)){status.Text="DatabaseMigrator Release 빌드 필요";return;}
        var argv=new System.Collections.Generic.List<string>{dll,command};
        if(group)argv.Add(((Group)groups.SelectedItem!).Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        argv.AddRange(extra);if(write)argv.AddRange(new[]{"--apply","--offline"});
        argv.AddRange(new[]{"--server-root",Path.Combine(root,"GameServer")});
        running=new CancellationTokenSource();actions.Enabled=groups.Enabled=offline.Enabled=false;cancel.Enabled=true;output.Clear();status.Text="실행 중…";
        try
        {
            var result=await ToolExecutionService.RunAsync("dotnet",argv.ToArray(),root,running.Token);
            output.Text=IncidentAnalysisService.Redact(result.StandardOutput+"\r\n"+result.StandardError);
            status.Text=result.ExitCode==0?"완료 · 결과 확인":"검토 필요 · 종료 코드 "+result.ExitCode;
        }
        catch(OperationCanceledException){status.Text="취소됨 · 쓰기 작업은 중간 상태 확인 필요";}
        finally{running.Dispose();running=null;actions.Enabled=groups.Enabled=offline.Enabled=true;cancel.Enabled=false;offline.Checked=false;}
    }
}
