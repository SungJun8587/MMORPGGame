using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LogRecoveryDialog : Form
{
    private readonly string root;
    private readonly TextBox config=new(), source=new(), quarantine=new();
    private readonly TextBox output=new(){Multiline=true,WordWrap=false,ReadOnly=true,ScrollBars=ScrollBars.Both,Dock=DockStyle.Fill};
    private readonly CheckBox offline=new(){Text="모든 서버와 수집기 중지 확인",AutoSize=true};
    private readonly Button apply=new(){Text="적용",Enabled=false,AutoSize=true};
    private readonly Button stop=new(){Text="취소",Enabled=false,AutoSize=true};
    private readonly TableLayoutPanel fields=new(){Dock=DockStyle.Top,Height=200,ColumnCount=3,RowCount=5,Padding=new Padding(8)};
    private CancellationTokenSource? running;
    private string? token;

    internal LogRecoveryDialog(string repository,string plan)
    {
        root=repository;
        Text="LogDB 재수집 및 장애 복구";
        Size=new Size(1040,620);
        MinimumSize=new Size(880,480);
        StartPosition=FormStartPosition.CenterParent;
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,160));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,100));
        for(int i=0;i<5;i++)fields.RowStyles.Add(new RowStyle(SizeType.Percent,20));
        void PathRow(int row,string title,TextBox box)
        {
            fields.Controls.Add(new Label{Text=title,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,row);
            box.Dock=DockStyle.Fill;
            fields.Controls.Add(box,1,row);
            box.TextChanged+=(_,_)=>{token=null;apply.Enabled=false;output.Clear();};
            var browse=new Button{Text="찾아보기",Dock=DockStyle.Fill};
            fields.Controls.Add(browse,2,row);
            browse.Click+=(_,_)=>{
                if(box==quarantine)
                {
                    using var dir=new FolderBrowserDialog();
                    if(dir.ShowDialog(this)==DialogResult.OK)box.Text=dir.SelectedPath;
                    return;
                }
                using var file=new OpenFileDialog{Filter=box==config?"실행 계획|LogServer.*.json":"확정 로그|*.jsonl"};
                if(box==config && Directory.Exists(plan))file.InitialDirectory=plan;
                if(file.ShowDialog(this)==DialogResult.OK)box.Text=file.FileName;
            };
        }
        PathRow(0,"수집기 실행 계획",config);
        PathRow(1,"격리 루트 (복원 시)",quarantine);
        PathRow(2,"원본 JSONL",source);
        var help=new Label{Dock=DockStyle.Fill,Text="격리 루트를 비우면 재수집합니다. 지정하면 격리된 파일을 원래 위치로 복사합니다. 적용 전 백업을 확인하세요."};
        fields.Controls.Add(help,0,3);fields.SetColumnSpan(help,3);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill};
        fields.Controls.Add(buttons,0,4);fields.SetColumnSpan(buttons,3);
        var preview=new Button{Text="미리보기",AutoSize=true};
        var history=new Button{Text="그룹 작업 이력",AutoSize=true};
        buttons.Controls.AddRange(new Control[]{preview,offline,apply,history});
        preview.Click+=async(_,_)=>await Execute(false,false);
        history.Click+=async(_,_)=>await Execute(false,true);
        apply.Click+=async(_,_)=>await Execute(true,false);
        stop.Click+=(_,_)=>running?.Cancel();
        stop.Dock=DockStyle.Bottom;
        Controls.Add(output);Controls.Add(fields);Controls.Add(stop);
        FormClosing+=(_,e)=>{if(running!=null){e.Cancel=true;running.Cancel();}};
        ToolTheme.Apply(this);
    }

    private async Task Execute(bool write,bool history)
    {
        if(running!=null)return;
        bool restore=!string.IsNullOrWhiteSpace(quarantine.Text);
        if(write && (token==null || !offline.Checked))
        {
            MessageBox.Show(this,"미리보기 후 서버 중지를 확인하세요.");return;
        }
        if(write && MessageBox.Show(this,(restore?"격리 파일을 복원":"선택 파일을 처음부터 재수집")+"합니다. 진행할까요?",
            Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        string? approved=token;
        token=null;
        running=new CancellationTokenSource();
        fields.Enabled=false;stop.Enabled=true;apply.Enabled=false;output.Text="검사 중…";
        try
        {
            string dll=Path.Combine(root,"DatabaseMigrator","Bin","Release","DatabaseMigrator.dll");
            if(!File.Exists(dll)){output.Text="DatabaseMigrator Release를 먼저 빌드하세요.";return;}
            using var doc=JsonDocument.Parse(File.ReadAllText(config.Text));
            var args=new List<string>{dll};
            if(history)args.AddRange(new[]{"--logdb-history",doc.RootElement.GetProperty("GroupId").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)});
            else
            {
                string baseDir=restore?quarantine.Text:Environment.ExpandEnvironmentVariables(doc.RootElement.GetProperty("Directory").GetString()!);
                if(!Path.IsPathFullyQualified(baseDir)||!Path.IsPathFullyQualified(source.Text)||!Path.IsPathFullyQualified(config.Text))
                    throw new InvalidDataException();
                args.AddRange(new[]{restore?"--recover-quarantine":"--recover-logdb",config.Text,Path.GetRelativePath(baseDir,source.Text)});
                if(restore)args.Add(baseDir);
                if(write)args.AddRange(new[]{"--apply",approved!,"--offline"});
            }
            args.AddRange(new[]{"--server-root",Path.Combine(root,"GameServer")});
            var result=await ToolExecutionService.RunAsync("dotnet",args,root,running.Token);
            output.Text=(result.ExitCode==0?"완료":"중단 · 설정과 파일, DB 상태를 확인하세요.")+"\r\n"+
                IncidentAnalysisService.Redact(result.StandardOutput+"\r\n"+result.StandardError);
            var match=Regex.Match(result.StandardOutput,@"(?m)^PLAN=([0-9A-F]{64})\r?$");
            if(!history&&!write&&result.ExitCode==0&&match.Success)token=match.Groups[1].Value;
        }
        catch(OperationCanceledException){output.Text="취소됨 · 이미 커밋된 배치는 유지됩니다. 다시 미리보기로 확인하세요.";}
        catch(Exception ex){output.Text="실행 실패 · 경로와 계획 파일을 확인하세요. "+ex.GetType().Name;}
        finally
        {
            running.Dispose();running=null;fields.Enabled=true;stop.Enabled=false;apply.Enabled=token!=null;offline.Checked=false;
        }
    }
}
