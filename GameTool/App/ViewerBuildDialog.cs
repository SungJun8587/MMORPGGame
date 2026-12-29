using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class ViewerBuildDialog : Form
{
    readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    readonly CheckBox publish = new() { Text = "게시 (publish)", AutoSize = true };
    readonly CheckBox noRestore = new() { Text = "복원 생략", AutoSize = true };
    readonly CheckBox binLog = new() { Text = "MSBuild binlog", AutoSize = true };
    readonly TextBox destination = new() { Width = 290, PlaceholderText = "게시 폴더 (게시할 때 필수)" };
    readonly Button start = new() { Text = "실행", Width = 85 };
    readonly Button cancel = new() { Text = "취소", Width = 75, Enabled = false };
    readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9) };
    readonly BatchedExecutionOutput batchedOutput;
    readonly Label outputMetrics = new()
    {
        Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true,
        Text = "로그 수신: 0 | 화면 출력: 0 | 대기: 0 | 화면 생략: 0 | 입력/출력: 0/0줄·초 | 상태: 정상",
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0)
    };
    CancellationTokenSource? active;

    public ViewerBuildDialog()
    {
        batchedOutput = new BatchedExecutionOutput(output);
        batchedOutput.MetricsUpdated += metrics =>
        {
            if (!IsDisposed && !Disposing)
                outputMetrics.Text = $"로그 수신: {metrics.Received:N0} | 화면 출력: {metrics.Displayed:N0} | 대기: {metrics.Pending:N0} | 화면 생략: {metrics.Dropped:N0} | 입력/출력: {metrics.InputPerSecond:N0}/{metrics.OutputPerSecond:N0}줄·초 | 상태: {metrics.Pressure}";
        };
        FormClosed += (_, _) => batchedOutput.Dispose();
        Text = "GameViewer 빌드/게시";
        Width = 1040; Height = 640; StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Debug", "Release" }); configuration.SelectedItem = "Release";
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 112, Padding = new Padding(8), AutoScroll = true };
        toolbar.Controls.Add(new Label { Text = "구성", AutoSize = true, Margin = new Padding(4, 8, 4, 0) });
        toolbar.Controls.Add(configuration); toolbar.Controls.Add(publish); toolbar.Controls.Add(noRestore); toolbar.Controls.Add(binLog);
        toolbar.Controls.Add(OutputFolderButton.WithPath(destination, fill: false)); toolbar.Controls.Add(start); toolbar.Controls.Add(cancel);
        Controls.Add(output); Controls.Add(toolbar); Controls.Add(outputMetrics);
        publish.CheckedChanged += (_, _) => destination.Enabled = publish.Checked;
        destination.Enabled = false;
        start.Click += async (_, _) => await RunAsync();
        cancel.Click += (_, _) => active?.Cancel();
        FormClosing += (_, _) => active?.Cancel();
    }

    static string? FindRoot()
    {
        foreach (var origin in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (DirectoryInfo? dir = new DirectoryInfo(origin); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "GameViewer", "App", "GameViewer.App.csproj")) && Directory.Exists(Path.Combine(dir.FullName, "GameTool")))
                    return dir.FullName;
        return null;
    }

    static string? FindScript(string root)
    {
        var source = Path.Combine(root, "GameTool", "Scripts", "Client", "Build", "Build-GameViewer.ps1");
        if (File.Exists(source)) return source;
        var deployed = Path.Combine(AppContext.BaseDirectory, "Scripts", "Client", "Build", "Build-GameViewer.ps1");
        return File.Exists(deployed) ? deployed : null;
    }

    void Log(string line) => batchedOutput.Enqueue(line);

    async Task RunAsync()
    {
        if (active != null) return;
        var root = FindRoot();
        if (root == null) { MessageBox.Show(this, "GameViewer 프로젝트 루트를 찾지 못했습니다."); return; }
        var script = FindScript(root);
        if (script == null) { MessageBox.Show(this, "GameTool/Scripts/Client/Build/Build-GameViewer.ps1 파일이 없습니다."); return; }
        string? target = null;
        if (publish.Checked)
        {
            if (string.IsNullOrWhiteSpace(destination.Text)) { MessageBox.Show(this, "게시 폴더를 지정하세요."); return; }
            target = Path.GetFullPath(destination.Text.Trim());
            if (Directory.Exists(target) || File.Exists(target)) { MessageBox.Show(this, "기존 게시 경로를 덮어쓸 수 없습니다."); return; }
            if (!Directory.Exists(Path.GetDirectoryName(target))) { MessageBox.Show(this, "게시 폴더의 상위 경로가 존재하지 않습니다."); return; }
        }
        active = new CancellationTokenSource();
        start.Enabled = false; cancel.Enabled = true; batchedOutput.Reset(); output.Clear();
        try
        {
            var args = new System.Collections.Generic.List<string>
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-RepositoryRoot", root, "-Configuration", configuration.SelectedItem?.ToString() ?? "Release"
            };
            if (publish.Checked) { args.Add("-Publish"); args.Add("-PublishDirectory"); args.Add(target!); }
            if (noRestore.Checked) args.Add("-NoRestore");
            if (binLog.Checked) args.Add("-BinLog");
            Log("실행: " + script);
            var exitCode = await ToolProcessRunner.RunAsync("powershell.exe", args, root, Log, active.Token);
            Log($"종료 코드: {exitCode}");
            if (exitCode != 0) Log("빌드/게시 실패: 출력 로그를 확인하세요.");
        }
        catch (OperationCanceledException) { Log("작업 취소됨"); }
        catch (Exception ex) { Log("오류: " + ex.Message); }
        finally { if (!IsDisposed && !Disposing) await batchedOutput.FlushRemainingAsync(); active.Dispose(); active = null; if (!IsDisposed && !Disposing) { start.Enabled = true; cancel.Enabled = false; } }
    }
}
