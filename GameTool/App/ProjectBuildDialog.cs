using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Builds only user-selected solutions/projects from shared project settings.</summary>
internal sealed class ProjectBuildDialog : Form
{
    private readonly string root;
    private readonly string? initialArea;
    private ProjectHealthSettingsLoader? loader;
    private bool refreshing;
    private readonly ComboBox areas = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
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

    internal ProjectBuildDialog(string repositoryRoot, string? area = null)
    {
        root = Path.GetFullPath(repositoryRoot);
        initialArea = area;
        Text = "빌드 관리";
        Size = new Size(960, 660);
        MinimumSize = new Size(760, 440);
        StartPosition = FormStartPosition.CenterParent;
        status.AutoEllipsis = true;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 138, ColumnCount = 1, RowCount = 3, Padding = new Padding(10, 8, 10, 2) };
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        var areaRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        areaRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
        areaRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        areaRow.Controls.Add(new Label { Text = "프로젝트", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        areaRow.Controls.Add(areas, 1, 0);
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
        top.Controls.Add(areaRow, 0, 0);
        top.Controls.Add(targetRow, 0, 1);
        top.Controls.Add(options, 0, 2);
        Controls.Add(log);
        Controls.Add(status);
        Controls.Add(top);
        refresh.Click += (_, _) => ReloadSettings();
        areas.SelectedIndexChanged += (_, _) => { if (!refreshing) DiscoverTargets(); };
        targets.SelectedIndexChanged += (_, _) => { run.Enabled = running == null && targets.SelectedItem is Target; };
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F5 && running == null) { ReloadSettings(); e.Handled = true; } };
        run.Click += async (_, _) => await RunBuildAsync();
        cancel.Click += (_, _) => { cancel.Enabled = false; running?.Cancel(); StopProcess(); };
        FormClosing += (_, _) => { running?.Cancel(); StopProcess(); };
        ReloadSettings(initialArea);
    }

    private sealed class Target
    {
        public string Path { get; }
        public Target(string path) => Path = path;
        public override string ToString() => System.IO.Path.GetFileName(Path) + " — " + Path;
    }

    private void ReloadSettings(string? preferredArea = null)
    {
        if (running != null) return;
        var previousArea = preferredArea ?? (areas.SelectedItem as ProjectBuildTarget)?.Id;
        var previousPath = (targets.SelectedItem as Target)?.Path;
        var previousConfig = configuration.SelectedItem?.ToString();
        var previousOperation = operation.SelectedItem?.ToString();
        refreshing = true;
        loader = null;
        run.Enabled = false;
        areas.Items.Clear();
        targets.Items.Clear();
        configuration.Items.Clear();
        operation.Items.Clear();
        try
        {
            var loaded = ProjectHealthSettingsLoader.Load(root);
            loaded.ValidateBuildSettings();
            loader = loaded;
            var prefs = loaded.Settings.BuildSettings!;
            configuration.Items.AddRange(prefs.Configurations);
            operation.Items.AddRange(prefs.Operations);
            configuration.SelectedItem = prefs.Configurations.Contains(previousConfig) ? previousConfig : prefs.DefaultConfiguration;
            operation.SelectedItem = prefs.Operations.Contains(previousOperation) ? previousOperation : prefs.DefaultOperation;
            foreach (var target in loaded.Settings.BuildTargets.Where(t => t.Enabled))
                areas.Items.Add(target);
            if (previousArea != null)
            {
                for (int i = 0; i < areas.Items.Count; i++)
                    if (areas.Items[i] is ProjectBuildTarget item && string.Equals(item.Id, previousArea, StringComparison.OrdinalIgnoreCase))
                    { areas.SelectedIndex = i; break; }
            }
            else if (areas.Items.Count > 0) areas.SelectedIndex = 0;
            if (areas.SelectedIndex < 0)
            {
                status.Text = previousArea == null ? "활성화된 빌드 프로젝트가 없습니다." : "비활성화되었거나 삭제된 프로젝트: " + previousArea + " | 다른 프로젝트를 선택하세요.";
                AppendLog(status.Text);
                return;
            }
            DiscoverTargets(previousPath);
        }
        catch (Exception ex)
        {
            loader = null;
            status.Text = "설정 읽기 실패: " + ex.Message;
            AppendLog(status.Text);
            run.Enabled = false;
        }
        finally { refreshing = false; }
    }

    private void DiscoverTargets(string? previousPath = null)
    {
        if (running != null) return;
        targets.Items.Clear();
        run.Enabled = false;
        if (loader == null || areas.SelectedItem is not ProjectBuildTarget area) return;
        try
        {
            var discovered = loader.Discover(area);
            foreach (var path in discovered.Paths) targets.Items.Add(new Target(path));
            foreach (var warning in discovered.Warnings) AppendLog("[확인 필요] " + warning);
            if (targets.Items.Count > 0)
            {
                int previousIndex = -1;
                for (int i = 0; i < targets.Items.Count; i++)
                    if (targets.Items[i] is Target item && string.Equals(item.Path, previousPath, StringComparison.OrdinalIgnoreCase))
                    { previousIndex = i; break; }
                targets.SelectedIndex = previousIndex >= 0 ? previousIndex : 0;
            }
            status.Text = $"빌드 대상 {targets.Items.Count}개 | 확인 필요 {discovered.Warnings.Count}개 | {loader.SettingsPath}";
            if (targets.Items.Count == 0) AppendLog(status.Text);
            run.Enabled = targets.Items.Count > 0;
        }
        catch (Exception ex)
        {
            targets.Items.Clear();
            status.Text = "대상 검색 실패: " + ex.Message;
            AppendLog(status.Text);
            run.Enabled = false;
        }
    }

    private async Task RunBuildAsync()
    {
        if (running != null || targets.SelectedItem is not Target selected ||
            areas.SelectedItem is not ProjectBuildTarget area || loader == null ||
            configuration.SelectedItem is not string config || operation.SelectedItem is not string command) return;
        try
        {
            // Re-read settings before execution: never run a removed/disabled/stale path.
            var current = ProjectHealthSettingsLoader.Load(root);
            current.ValidateBuildSettings();
            var prefs = current.Settings.BuildSettings!;
            var currentArea = current.GetTarget(area.Id);
            if (!prefs.Configurations.Contains(config) || !prefs.Operations.Contains(command) ||
                !current.Discover(currentArea).Paths.Contains(selected.Path, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("빌드 대상 또는 옵션이 변경되었습니다. 대상 새로 고침 후 다시 선택하세요.");
        }
        catch (Exception ex)
        {
            status.Text = "빌드 대상 검증 실패: " + ex.Message;
            AppendLog(status.Text);
            run.Enabled = false;
            return;
        }
        var tokenSource = new CancellationTokenSource();
        running = tokenSource;
        run.Enabled = false;
        refresh.Enabled = false;
        areas.Enabled = targets.Enabled = configuration.Enabled = operation.Enabled = false;
        cancel.Enabled = true;
        var stopwatch = Stopwatch.StartNew();
        var path = selected.Path;
        var cliCommand = command == "rebuild" ? "build" : command;
        log.Clear();
        AppendLog("dotnet " + cliCommand + " \"" + path + "\" --configuration " + config + (command == "rebuild" ? " -t:Rebuild" : ""));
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
            info.ArgumentList.Add(cliCommand);
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("--configuration");
            info.ArgumentList.Add(config);
            if (command == "rebuild") info.ArgumentList.Add("-t:Rebuild");
            using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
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
                areas.Enabled = targets.Enabled = configuration.Enabled = operation.Enabled = true;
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
                string captured = line;
                try
                {
                    if (InvokeRequired) BeginInvoke(new Action(() => AppendLog(captured)));
                    else AppendLog(captured);
                }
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
