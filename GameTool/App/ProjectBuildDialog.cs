using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Builds only user-selected solutions/projects under a fixed repository subdirectory.</summary>
internal sealed class ProjectBuildDialog : Form
{
    private readonly string root;
    private readonly string area;
    private readonly ComboBox targets = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly ComboBox operation = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly Button run = new() { Text = "빌드 실행", Width = 115 };
    private readonly Button cancel = new() { Text = "취소", Width = 85, Enabled = false };
    private readonly Button refresh = new() { Text = "대상 새로 고침", Width = 130 };
    private readonly RichTextBox log = new() { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 30, Text = "대기", Padding = new Padding(10, 6, 0, 0) };
    private CancellationTokenSource? running;
    private Process? activeProcess;

    internal ProjectBuildDialog(string repositoryRoot, string area)
    {
        if (area != "GameServer" && area != "GameViewer" && area != "GameTool")
            throw new ArgumentException("지원하지 않는 빌드 대상", nameof(area));
        root = Path.GetFullPath(repositoryRoot);
        this.area = area;
        Text = area + " 빌드";
        Size = new Size(930, 640);
        MinimumSize = new Size(720, 440);
        StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Release", "Debug" });
        configuration.SelectedIndex = 0;
        operation.Items.AddRange(new object[] { "build", "rebuild", "clean" });
        operation.SelectedIndex = 0;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 96, ColumnCount = 1, RowCount = 2, Padding = new Padding(10, 8, 10, 2) };
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        var targetRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
        targetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        targetRow.Controls.Add(new Label { Text = "빌드 대상", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        targetRow.Controls.Add(targets, 1, 0);
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        options.Controls.Add(new Label { Text = "구성", Width = 40, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0, 9, 0, 0) });
        options.Controls.Add(configuration);
        options.Controls.Add(new Label { Text = "작업", Width = 40, Padding = new Padding(0, 9, 0, 0) });
        options.Controls.Add(operation);
        options.Controls.Add(run);
        options.Controls.Add(cancel);
        options.Controls.Add(refresh);
        top.Controls.Add(targetRow, 0, 0);
        top.Controls.Add(options, 0, 1);
        Controls.Add(log);
        Controls.Add(status);
        Controls.Add(top);
        refresh.Click += (_, _) => DiscoverTargets();
        run.Click += async (_, _) => await RunBuildAsync();
        cancel.Click += (_, _) => { cancel.Enabled = false; running?.Cancel(); StopProcess(); };
        FormClosing += (_, _) => { running?.Cancel(); StopProcess(); };
        DiscoverTargets();
    }

    private sealed class Target
    {
        public string Path { get; }
        public Target(string path) => Path = path;
        public override string ToString() => System.IO.Path.GetFileName(Path) + " — " + Path;
    }

    private void DiscoverTargets()
    {
        targets.Items.Clear();
        var directory = Path.Combine(root, area);
        // Accept either the repository root or the selected project directory.
        if (!Directory.Exists(directory) &&
            string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), area, StringComparison.OrdinalIgnoreCase))
            directory = root;
        if (!Directory.Exists(directory))
        {
            status.Text = "대상 폴더가 없습니다: " + directory;
            run.Enabled = false;
            return;
        }
        try
        {
            // Only project and solution files within the selected area are listed.
            // Check the root solution first. Recursive discovery may fail on inaccessible
            // child directories, but the root solution must still be available.
            var paths = EnumerateBuildTargets(directory)
                .Where(p => p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Where(p => !p.Split(Path.DirectorySeparatorChar).Any(s =>
                    s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    s.Equals(".vs", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var path in paths) targets.Items.Add(new Target(path));
            if (targets.Items.Count == 0)
            {
                var expected = Path.Combine(directory, area + ".sln");
                status.Text = File.Exists(expected)
                    ? "솔루션이 존재하지만 검색 목록에 추가하지 못했습니다: " + expected
                    : "빌드 대상 없음 (검색 경로: " + directory + ")";
            }
            if (targets.Items.Count > 0) targets.SelectedIndex = 0;
            run.Enabled = targets.Items.Count > 0;
            if (targets.Items.Count > 0)
                status.Text = "빌드 대상 " + targets.Items.Count + "개 발견 (" + directory + ")";
        }
        catch (Exception ex)
        {
            status.Text = "대상 검색 실패: " + ex.Message;
            run.Enabled = false;
        }
    }

    private static IEnumerable<string> EnumerateBuildTargets(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] files;
            try { files = Directory.GetFiles(current); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files)
                if (file.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    yield return file;
            string[] children;
            try { children = Directory.GetDirectories(current); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".vs", StringComparison.OrdinalIgnoreCase)) continue;
                pending.Push(child);
            }
        }
    }

    private async Task RunBuildAsync()
    {
        if (running != null || targets.SelectedItem is not Target selected) return;
        var tokenSource = new CancellationTokenSource();
        running = tokenSource;
        run.Enabled = false;
        refresh.Enabled = false;
        cancel.Enabled = true;
        var stopwatch = Stopwatch.StartNew();
        var path = selected.Path;
        var command = operation.SelectedItem?.ToString() ?? "build";
        var config = configuration.SelectedItem?.ToString() ?? "Release";
        log.Clear();
        AppendLog("dotnet " + command + " \"" + path + "\" --configuration " + config);
        try
        {
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            // Force the .NET CLI to emit UTF-8 rather than a legacy Windows code page.
            info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "ko-KR";
            info.Environment["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "1";
            info.ArgumentList.Add(command);
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("--configuration");
            info.ArgumentList.Add(config);
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            activeProcess = process;
            if (!process.Start()) throw new InvalidOperationException("dotnet 프로세스를 시작하지 못했습니다.");
            var stdout = PumpAsync(process.StandardOutput);
            var stderr = PumpAsync(process.StandardError);
            using var cancellation = tokenSource.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            });
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            var result = tokenSource.IsCancellationRequested ? "취소됨" : process.ExitCode == 0 ? "성공" : "실패";
            status.Text = $"{result} | 종료 코드 {process.ExitCode} | {stopwatch.Elapsed.TotalSeconds:F1}초";
            AppendLog(status.Text);
            process.Dispose();
        }
        catch (Exception ex)
        {
            status.Text = "빌드 실행 오류: " + ex.Message;
            AppendLog(status.Text);
        }
        finally
        {
            activeProcess = null;
            running = null;
            tokenSource.Dispose();
            if (!IsDisposed && !Disposing)
            {
                run.Enabled = targets.Items.Count > 0;
                refresh.Enabled = true;
                cancel.Enabled = false;
            }
        }
    }

    private async Task PumpAsync(StreamReader reader)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (!IsDisposed && !Disposing)
            {
                try { BeginInvoke(new Action(() => AppendLog(line))); }
                catch (InvalidOperationException) { break; }
            }
        }
    }

    private void AppendLog(string line)
    {
        if (IsDisposed || Disposing) return;
        log.AppendText(line + Environment.NewLine);
        if (log.TextLength > 1000000) log.Text = log.Text.Substring(log.TextLength - 700000);
        log.SelectionStart = log.TextLength;
        log.ScrollToCaret();
    }

    private void StopProcess()
    {
        try { if (activeProcess is { HasExited: false }) activeProcess.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
