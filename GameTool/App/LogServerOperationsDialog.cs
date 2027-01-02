using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LogServerOperationsDialog : Form
{
    private readonly string root;
    private readonly TextBox plan = new() { Dock = DockStyle.Fill };
    private readonly TextBox audit = new() { Dock = DockStyle.Fill };
    private readonly TextBox config = new() { Dock = DockStyle.Fill };
    private readonly TextBox binary = new() { Dock = DockStyle.Fill };
    private readonly TextBox result = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
        WordWrap = false, ScrollBars = ScrollBars.Both, Font = new Font("Consolas", 10) };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    private readonly TableLayoutPanel layout = new() { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 7, Padding = new Padding(12) };
    private bool busy;
    private readonly LogServerMonitorPanel monitor;

    internal LogServerOperationsDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "LogServer 운영 관리"; Size = new Size(1320, 780); MinimumSize = new Size(950, 600);
        StartPosition = FormStartPosition.CenterParent;
        config.Text = Path.Combine(root, "GameServer", "Config");
        audit.Text = Path.Combine(root, "GameServer", "Bin", "Release", "AuditLogs");
        plan.Text = Path.Combine(root, "GameServer", "LogServerPlans", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        binary.Text = Path.Combine(root, "GameServer", "Bin", "Release", "Game.LogServer.dll");
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        for (int i = 0; i < 4; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        AddPath(0, "서버 Config", config, false);
        AddPath(1, "이벤트 로그 폴더", audit, false);
        AddPath(2, "실행 계획 폴더", plan, false);
        AddPath(3, "LogServer DLL", binary, true);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true };
        AddAction(actions, "새 계획 생성", CreatePlanAsync);
        AddAction(actions, "계획 검증", () => CommandAsync("validate"));
        AddAction(actions, "DB 연결·스키마 검사", () => CommandAsync("check"));
        AddAction(actions, "DatabaseMigrator LogDB 검증", ValidateLogDbAsync);
        AddAction(actions, "로그 재수집 · 복구", () => { using var dialog=new LogRecoveryDialog(root,plan.Text); dialog.ShowDialog(this); return Task.CompletedTask; });
        AddAction(actions, "LogDB 통합 관리", () => {using var dialog=new LogDbAdministrationDialog(root);dialog.ShowDialog(this);return Task.CompletedTask;});
        AddAction(actions, "통합 시작", StartAsync);
        AddAction(actions, "정상 종료 요청", StopAsync);
        AddAction(actions, "상태 갱신", () => CommandAsync("status"));
        AddAction(actions, "계획 폴더 열기", OpenPlanAsync);
        AddAction(actions, "저장 공간 · 보존 정책", () =>
        {
            using var dialog=new EventLogStorageDialog(config.Text,audit.Text);
            dialog.ShowDialog(this);
            status.Text="저장 공간·보존 정책 창 닫힘";
            return Task.CompletedTask;
        });
        layout.Controls.Add(actions, 0, 4); layout.SetColumnSpan(actions, 3);
        var help = new Label { Dock = DockStyle.Fill, Text =
            "활성 그룹 및 Global 범위만 시작합니다. 연결 문자열은 기존 환경 변수로 준비하세요. " +
            "LogDB 생성·변경은 DatabaseMigrator에서 실행합니다. DB 검사는 읽기 전용이며, 프로세스 실행 상태는 DB 수집 정상 여부를 보장하지 않습니다. " +
            "종료는 이 계획의 감독 프로세스에만 요청하며 다른 서버는 중지하지 않습니다." };
        layout.Controls.Add(help, 0, 5); layout.SetColumnSpan(help, 3);
        layout.Controls.Add(result, 0, 6); layout.SetColumnSpan(result, 3);
        monitor=new LogServerMonitorPanel(()=>config.Text,()=>plan.Text,()=>audit.Text);
        var tabs=new TabControl{Dock=DockStyle.Fill};
        var operations=new TabPage("실행 계획 · 프로세스");operations.Controls.Add(layout);operations.Controls.Add(status);
        var monitoring=new TabPage("수집 모니터링");monitoring.Controls.Add(monitor);
        tabs.TabPages.Add(operations);tabs.TabPages.Add(monitoring);
        tabs.Selecting+=(_,e)=>{if(busy)e.Cancel=true;};
        tabs.SelectedIndexChanged+=(_,_)=>monitor.SetActive(tabs.SelectedTab==monitoring);
        Controls.Add(tabs);
        FormClosing += (_, e) => { if (busy) e.Cancel = true; else monitor.SetActive(false); };
        StudioTheme.Apply(this);
    }

    private void AddPath(int row, string name, TextBox box, bool isFile)
    {
        layout.Controls.Add(new Label { Text = name, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
        layout.Controls.Add(box, 1, row);
        var browse = new Button { Text = "선택", Dock = DockStyle.Fill };
        browse.Click += (_, _) =>
        {
            if (isFile)
            {
                using var dialog = new OpenFileDialog { Filter = "LogServer DLL|Game.LogServer.dll", CheckFileExists = true };
                if (dialog.ShowDialog(this) == DialogResult.OK) box.Text = dialog.FileName;
            }
            else
            {
                using var dialog = new FolderBrowserDialog { ShowNewFolderButton = true, Description = name };
                if (Directory.Exists(box.Text)) dialog.SelectedPath = box.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK) box.Text = dialog.SelectedPath;
            }
        };
        layout.Controls.Add(browse, 2, row);
    }

    private void AddAction(FlowLayoutPanel panel, string name, Func<Task> action)
    {
        var button = new Button { Text = name, AutoSize = true, Height = 32 };
        button.Click += async (_, _) => await SafeAsync(action);
        panel.Controls.Add(button);
    }

    private async Task SafeAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true; layout.Enabled = false; status.Text = "처리 중...";
        try { await action(); }
        catch (Exception ex) { status.Text = "실패: " + ex.GetType().Name; result.Text = ex.Message; }
        finally { busy = false; layout.Enabled = true; }
    }

    private ProcessStartInfo Python(string script, bool detached = false)
    {
        string path = Path.Combine(root, "GameTool", "Scripts", "Server", script);
        if (!File.Exists(path)) throw new FileNotFoundException("운영 스크립트가 없습니다.", path);
        var info = new ProcessStartInfo("py") { WorkingDirectory = root, UseShellExecute = detached };
        if (!detached)
        {
            info.CreateNoWindow = true; info.RedirectStandardOutput = true; info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8; info.StandardErrorEncoding = Encoding.UTF8;
            info.Environment["PYTHONUTF8"] = "1";
        }
        info.ArgumentList.Add("-3"); info.ArgumentList.Add("-X"); info.ArgumentList.Add("utf8"); info.ArgumentList.Add(path);
        return info;
    }

    private static void Args(ProcessStartInfo info, params string[] values)
    {
        foreach (string value in values) info.ArgumentList.Add(value);
    }

    private ProcessStartInfo Stack(string command, bool detached = false)
    {
        var info = Python(Path.Combine("Process", "LogServerStack.py"), detached);
        Args(info, command, "--plan", Path.GetFullPath(plan.Text));
        if (command is "start" or "check") Args(info, "--binary", Path.GetFullPath(binary.Text));
        return info;
    }

    private async Task<int> ExecuteAsync(ProcessStartInfo info)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Python 실행 실패");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        result.Text = await output + Environment.NewLine + await errors;
        status.Text = process.ExitCode == 0 ? "완료" : "실패 (종료 코드 " + process.ExitCode + ")";
        return process.ExitCode;
    }

    private async Task CreatePlanAsync()
    {
        string destination = Path.GetFullPath(plan.Text);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("계획 폴더는 존재하지 않는 새 경로를 입력하세요.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var info = Python(Path.Combine("Configuration", "Plan-LogServer.py"));
        Args(info, "--config", Path.GetFullPath(config.Text), "--audit-root", Path.GetFullPath(audit.Text),
            "--output", destination);
        await ExecuteAsync(info);
    }

    private async Task ValidateLogDbAsync()
    {
        string source=Path.Combine(root,"GameServer");
        if(!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.Text)),Path.Combine(source,"Config"),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DatabaseMigrator 검증은 원본 GameServer/Config와 일치해야 합니다.");
        string dll=Path.Combine(root,"DatabaseMigrator","Bin","Release","DatabaseMigrator.dll");
        if(!File.Exists(dll))throw new FileNotFoundException("DatabaseMigrator Release 빌드를 먼저 실행하세요.",dll);
        using var dialog=new OpenFileDialog { Filter="LogServer 설정|LogServer.*.json",InitialDirectory=Path.GetFullPath(plan.Text),CheckFileExists=true };
        if(dialog.ShowDialog(this)!=DialogResult.OK){status.Text="취소";return;}
        var info=new ProcessStartInfo("dotnet"){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        Args(info,dll,"--validate-logdb",dialog.FileName,"--server-root",source);
        await ExecuteAsync(info);
    }

    private async Task CommandAsync(string command) => await ExecuteAsync(Stack(command));

    private async Task StartAsync()
    {
        if (await ExecuteAsync(Stack("validate")) != 0) return;
        if (MessageBox.Show(this, "활성 그룹의 LogServer와 Relay를 별도 콘솔에서 시작하시겠습니까? DB 설정 및 환경 변수가 준비되어 있어야 합니다.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            status.Text = "취소"; return;
        }
        using var child = Process.Start(Stack("start", true)) ?? throw new InvalidOperationException("감독 프로세스 실행 실패");
        status.Text = "시작 요청 전송. 상태 갱신으로 실행 결과를 확인하세요.";
    }

    private async Task StopAsync()
    {
        if (MessageBox.Show(this, "선택한 계획의 감독 프로세스에 정상 종료를 요청하시겠습니까?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            await CommandAsync("stop");
        else status.Text = "취소";
    }

    private Task OpenPlanAsync()
    {
        string path = Path.GetFullPath(plan.Text);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("계획 폴더가 없습니다.");
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        status.Text = "폴더 열기 요청";
        return Task.CompletedTask;
    }
}
