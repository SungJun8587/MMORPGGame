using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class BuildPerformanceDialog : Form
{
    readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    readonly NumericUpDown runs = new() { Minimum = 2, Maximum = 20, Value = 3, Width = 65 };
    readonly CheckBox noRestore = new() { Text = "복원 생략", AutoSize = true };
    readonly CheckBox detailed = new() { Text = "상세 로그", AutoSize = true };
    readonly Button start = new() { Text = "측정 시작", Width = 110 };
    readonly Button logBenchmark = new() { Text = "로그 부하 테스트", AutoSize = true };
    readonly Button cancel = new() { Text = "취소", Width = 80, Enabled = false };
    readonly TextBox log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9) };
    readonly BatchedExecutionOutput batchedOutput;
    readonly Label outputMetrics = new()
    {
        Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true,
        Text = "로그 수신: 0 | 화면 출력: 0 | 대기: 0 | 화면 생략: 0 | 입력/출력: 0/0줄·초 | 상태: 정상",
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0)
    };
    CancellationTokenSource? active;

    private readonly string? repositoryRoot;

    public BuildPerformanceDialog(string? repositoryRoot = null)
    {
        this.repositoryRoot = repositoryRoot;
        batchedOutput = new BatchedExecutionOutput(log);
        batchedOutput.MetricsUpdated += metrics =>
        {
            if (!IsDisposed && !Disposing)
                outputMetrics.Text = $"로그 수신: {metrics.Received:N0} | 화면 출력: {metrics.Displayed:N0} | 대기: {metrics.Pending:N0} | 화면 생략: {metrics.Dropped:N0} | 입력/출력: {metrics.InputPerSecond:N0}/{metrics.OutputPerSecond:N0}줄·초 | 상태: {metrics.Pressure}";
        };
        FormClosed += (_, _) => batchedOutput.Dispose();
        Text = "GameViewer 빌드 성능 측정";
        Width = 900; Height = 620; StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Debug", "Release" });
        configuration.SelectedIndex = 0;
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8), WrapContents = false };
        top.Controls.Add(new Label { Text = "구성", AutoSize = true, Margin = new Padding(3, 8, 3, 0) });
        top.Controls.Add(configuration);
        top.Controls.Add(new Label { Text = "반복", AutoSize = true, Margin = new Padding(12, 8, 3, 0) });
        top.Controls.Add(runs);
        top.Controls.Add(noRestore); top.Controls.Add(detailed); top.Controls.Add(start); top.Controls.Add(cancel); top.Controls.Add(logBenchmark);
        Controls.Add(log); Controls.Add(top); Controls.Add(outputMetrics);
        start.Click += async (_, _) => await RunAsync();
        logBenchmark.Click += (_, _) => { using var dialog = new LogThroughputBenchmarkDialog(); dialog.ShowDialog(this); };
        cancel.Click += (_, _) => active?.Cancel();
        FormClosing += (_, _) => active?.Cancel();
    }

    static string LocateRepository()
    {
        // The script is copied into Bin/<config>/Scripts/Client/Diagnostics at build time.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameViewer", "App", "GameViewer.App.csproj")) &&
                Directory.Exists(Path.Combine(dir.FullName, "GameTool"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("GameViewer/App/GameViewer.App.csproj가 있는 저장소 루트를 찾지 못했습니다.");
    }

    void AppendLine(string line) => batchedOutput.Enqueue(line);

    async Task RunAsync()
    {
        if (active != null) return;
        string repository, script;
        try
        {
            repository = repositoryRoot ?? LocateRepository();
            script = Path.Combine(AppContext.BaseDirectory, "Scripts", "Client", "Diagnostics", "Measure-GameViewerBuildTime.ps1");
            if (!File.Exists(script))
                script = Path.Combine(repository, "GameTool", "Scripts", "Client", "Diagnostics", "Measure-GameViewerBuildTime.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("측정 스크립트를 찾을 수 없습니다.", script);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "GT10", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
        active = new CancellationTokenSource();
        start.Enabled = false; cancel.Enabled = true;
        batchedOutput.Reset(); log.Clear(); log.AppendText("저장소: " + repository + Environment.NewLine + "스크립트: " + script + Environment.NewLine);
        try
        {
            var args = new System.Collections.Generic.List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-RepositoryRoot", repository, "-Configuration", configuration.SelectedItem!.ToString()!, "-Runs", runs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (noRestore.Checked) args.Add("-NoRestore");
            if (detailed.Checked) args.Add("-Detailed");
            var exitCode = await ToolProcessRunner.RunAsync(
                "powershell.exe", args, repository, AppendLine, active.Token);
            AppendLine("종료 코드: " + exitCode);
            if (exitCode != 0 && !IsDisposed && !Disposing)
                MessageBox.Show(this, "빌드 측정 실패. 로그를 확인하세요.", "GT10", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (OperationCanceledException) { AppendLine("측정이 취소되었습니다."); }
        catch (Exception ex) { AppendLine("오류: " + ex.Message); }
        finally { if (!IsDisposed && !Disposing) await batchedOutput.FlushRemainingAsync(); active.Dispose(); active = null; if (!IsDisposed && !Disposing) { start.Enabled = true; cancel.Enabled = false; } }
    }
}
