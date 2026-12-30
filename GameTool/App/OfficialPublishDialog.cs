using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class OfficialPublishDialog : Form
{
    readonly ComboBox target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    readonly ComboBox runtime = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    readonly CheckBox selfContained = new() { Text = "Self-contained (서버)", AutoSize = true };
    readonly TextBox destination = new() { Width = 340, PlaceholderText = "새 배포 폴더의 전체 경로" };
    readonly Button run = new() { Text = "검증 포함 배포", AutoSize = true };
    readonly Button stop = new() { Text = "취소", AutoSize = true, Enabled = false };
    readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9) };
    readonly BatchedExecutionOutput batchedOutput;
    readonly Label outputMetrics = new()
    {
        Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true,
        Text = "로그 수신: 0 | 화면 출력: 0 | 대기: 0 | 화면 생략: 0 | 입력/출력: 0/0줄·초 | 상태: 정상",
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0)
    };
    readonly string? repositoryRoot;
    CancellationTokenSource? cancellation;
    internal bool IsWorkRunning => cancellation != null;
    internal void RequestCancel() => cancellation?.Cancel();

    public OfficialPublishDialog() : this(null) { }

    internal OfficialPublishDialog(string? repositoryRoot)
    {
        this.repositoryRoot = repositoryRoot;
        batchedOutput = new BatchedExecutionOutput(log);
        batchedOutput.MetricsUpdated += metrics =>
        {
            if (!IsDisposed && !Disposing)
                outputMetrics.Text = $"로그 수신: {metrics.Received:N0} | 화면 출력: {metrics.Displayed:N0} | 대기: {metrics.Pending:N0} | 화면 생략: {metrics.Dropped:N0} | 입력/출력: {metrics.InputPerSecond:N0}/{metrics.OutputPerSecond:N0}줄·초 | 상태: {metrics.Pressure}";
        };
        FormClosed += (_, _) => batchedOutput.Dispose();
        Text = "정식 배포 관리자";
        Width = 1100; Height = 650; StartPosition = FormStartPosition.CenterParent;
        target.Items.AddRange(new object[] { "GameViewer", "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" }); target.SelectedIndex = 0;
        runtime.Items.AddRange(new object[] { "win-x64", "linux-x64", "linux-arm64" }); runtime.SelectedIndex = 0;
        var panel = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 104, Padding = new Padding(8), AutoScroll = true };
        panel.Controls.AddRange(new Control[] { target, runtime, selfContained, OutputFolderButton.WithPath(destination, fill: false), run, stop });
        Controls.Add(log); Controls.Add(panel); Controls.Add(outputMetrics);
        target.SelectedIndexChanged += (_, _) => { runtime.Enabled = selfContained.Enabled = target.SelectedIndex != 0; };
        runtime.Enabled = selfContained.Enabled = false;
        run.Click += async (_, _) => await ExecuteAsync();
        stop.Click += (_, _) => cancellation?.Cancel();
        FormClosing += (_, e) => { if (IsWorkRunning) { e.Cancel = true; RequestCancel(); } };
    }

    static string? FindRoot()
    {
        foreach (var origin in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (DirectoryInfo? d = new DirectoryInfo(origin); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "GameViewer", "App", "GameViewer.App.csproj")) && Directory.Exists(Path.Combine(d.FullName, "GameTool"))) return d.FullName;
        return null;
    }
    void Append(string line) => batchedOutput.Enqueue(line);

    async Task ExecuteAsync()
    {
        if (cancellation != null) return;
        var root = repositoryRoot ?? FindRoot();
        if (root == null) { MessageBox.Show(this, "프로젝트 루트를 찾을 수 없습니다."); return; }
        var viewer = target.SelectedIndex == 0;
        var scriptName = viewer ? "Publish-GameViewer.ps1" : "Publish-GameServer.ps1";
        var scriptFolder = Path.Combine(viewer ? "Client" : "Server", "Deployment");
        var script = Path.Combine(root, "GameTool", "Scripts", scriptFolder, scriptName);
        if (!File.Exists(script)) script = Path.Combine(AppContext.BaseDirectory, "Scripts", scriptFolder, scriptName);
        if (!File.Exists(script)) { MessageBox.Show(this, "배포 스크립트가 없습니다: " + scriptName); return; }
        if (string.IsNullOrWhiteSpace(destination.Text)) { MessageBox.Show(this, "배포 경로를 입력하세요."); return; }
        string outputPath;
        try { outputPath = Path.GetFullPath(destination.Text.Trim()); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); return; }
        if (Directory.Exists(outputPath) || File.Exists(outputPath) || !Directory.Exists(Path.GetDirectoryName(outputPath)))
        { MessageBox.Show(this, "출력 폴더는 존재하지 않아야 하며 상위 폴더는 존재해야 합니다."); return; }
        var preflight = OperationPreflight.Publish(root, outputPath,
            new[] { viewer ? OperationPreflight.ViewerProject(root) : OperationPreflight.ServerProject(root, target.SelectedItem!.ToString()!) },
            script, outside: !viewer, python: true);
        if (viewer) preflight.ViewerInputs(); else preflight.ServerInputs();
        if (!OperationPreflightDialog.Confirm(this, "정식 배포", $"{target.SelectedItem} / Release\n{outputPath}", preflight)) return;
        string versionTarget = target.SelectedItem!.ToString()! + (viewer ? "" : " / " + runtime.SelectedItem!.ToString());
        cancellation = new CancellationTokenSource(); run.Enabled = false; stop.Enabled = true; batchedOutput.Reset(); log.Clear();
        try
        {
            var args = new System.Collections.Generic.List<string>
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", script, "-RepositoryRoot", root, "-Output", outputPath
            };
            if (!viewer)
            {
                args.Add("-Role"); args.Add(target.SelectedItem!.ToString()!);
                args.Add("-Runtime"); args.Add(runtime.SelectedItem!.ToString()!);
                if (selfContained.Checked) args.Add("-SelfContained");
            }
            var exitCode = await ToolProcessRunner.RunAsync(
                "powershell.exe", args, root, Append, cancellation.Token);
            if (exitCode == 0)
            {
                Append("배포 및 스크립트 검증 완료: " + outputPath);
                Append("버전 SHA-256 기준 기록 중…");
                Append(await ReleaseVersionStore.RecordSuccessAsync(root, outputPath, versionTarget, "정식 배포", cancellation.Token));
            }
            else Append("배포 실패 (exit=" + exitCode + "). 생성된 출력물은 사용하지 마세요.");
        }
        catch (OperationCanceledException)
        {
            Append("사용자 취소: 배포 출력 폴더를 확인하고 폐기하세요.");
        }
        catch (Exception ex) { Append("실행 오류: " + ex.Message); }
        finally { if (!IsDisposed && !Disposing) await batchedOutput.FlushRemainingAsync(); cancellation.Dispose(); cancellation = null; if (!IsDisposed && !Disposing) { run.Enabled = true; stop.Enabled = false; } }
    }
}
