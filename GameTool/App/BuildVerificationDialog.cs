using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class BuildVerificationDialog : Form
{
    readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    readonly CheckBox viewer = new() { Text = "GameViewer 빌드 포함", AutoSize = true };
    readonly CheckBox core = new() { Text = "Core 테스트 포함", AutoSize = true };
    readonly Button run = new() { Text = "검증 시작", Width = 110 };
    readonly Button stop = new() { Text = "취소", Width = 75, Enabled = false };
    readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9) };
    readonly BatchedExecutionOutput batchedOutput;
    readonly Label outputMetrics = new()
    {
        Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true,
        Text = "로그 수신: 0 | 화면 출력: 0 | 대기: 0 | 화면 생략: 0 | 입력/출력: 0/0줄·초 | 상태: 정상",
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0)
    };
    CancellationTokenSource? cancellation;

    public BuildVerificationDialog()
    {
        batchedOutput = new BatchedExecutionOutput(output);
        batchedOutput.MetricsUpdated += metrics =>
        {
            if (!IsDisposed && !Disposing)
                outputMetrics.Text = $"로그 수신: {metrics.Received:N0} | 화면 출력: {metrics.Displayed:N0} | 대기: {metrics.Pending:N0} | 화면 생략: {metrics.Dropped:N0} | 입력/출력: {metrics.InputPerSecond:N0}/{metrics.OutputPerSecond:N0}줄·초 | 상태: {metrics.Pressure}";
        };
        FormClosed += (_, _) => batchedOutput.Dispose();
        Text = "빌드 및 회귀 검증";
        Width = 950; Height = 620; StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Debug", "Release" }); configuration.SelectedItem = "Release";
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(8), WrapContents = false };
        toolbar.Controls.Add(new Label { Text = "구성", AutoSize = true, Margin = new Padding(4, 8, 4, 0) });
        toolbar.Controls.Add(configuration); toolbar.Controls.Add(viewer); toolbar.Controls.Add(core);
        toolbar.Controls.Add(run); toolbar.Controls.Add(stop);
        Controls.Add(output); Controls.Add(toolbar); Controls.Add(outputMetrics);
        run.Click += async (_, _) => await ExecuteAsync();
        stop.Click += (_, _) => cancellation?.Cancel();
        FormClosing += (_, _) => cancellation?.Cancel();
    }

    static string? FindRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; dir != null && i < 9; i++, dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "GameServer", "Game.sln")) && Directory.Exists(Path.Combine(dir.FullName, "GameTool")))
                    return dir.FullName;
        }
        return null;
    }

    static string? FindScript(string root)
    {
        var source = Path.Combine(root, "GameTool", "Scripts", "Build", "Verify-GameSolutionBuild.ps1");
        if (File.Exists(source)) return source;
        var deployed = Path.Combine(AppContext.BaseDirectory, "Scripts", "Build", "Verify-GameSolutionBuild.ps1");
        return File.Exists(deployed) ? deployed : null;
    }

    void Log(string value) => batchedOutput.Enqueue(value);

    async Task ExecuteAsync()
    {
        if (cancellation != null) return;
        var root = FindRoot();
        if (root == null) { MessageBox.Show(this, "프로젝트 루트(GameServer/Game.sln)를 찾을 수 없습니다."); return; }
        var script = FindScript(root);
        if (script == null) { MessageBox.Show(this, "GameTool/Scripts/Client/Build/Verify-GameSolutionBuild.ps1 파일이 없습니다."); return; }
        cancellation = new CancellationTokenSource();
        run.Enabled = false; stop.Enabled = true; batchedOutput.Reset(); output.Clear();
        try
        {
            var args = new System.Collections.Generic.List<string>
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-RepositoryRoot", root, "-Configuration", configuration.SelectedItem?.ToString() ?? "Release"
            };
            if (viewer.Checked) args.Add("-IncludeViewerApp");
            if (core.Checked) args.Add("-IncludeCoreTests");
            Log("실행: " + script);
            var exitCode = await ToolProcessRunner.RunAsync("powershell.exe", args, root, Log, cancellation.Token);
            Log($"종료 코드: {exitCode}");
            if (exitCode != 0) Log("회귀 검증 실패: 출력 로그를 확인하세요.");
        }
        catch (OperationCanceledException) { Log("작업 취소됨"); }
        catch (Exception ex) { Log("오류: " + ex.Message); }
        finally { if (!IsDisposed && !Disposing) await batchedOutput.FlushRemainingAsync(); cancellation.Dispose(); cancellation = null; if (!IsDisposed && !Disposing) { run.Enabled = true; stop.Enabled = false; } }
    }
}
