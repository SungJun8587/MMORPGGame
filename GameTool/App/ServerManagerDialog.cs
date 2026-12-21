using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT07: manages only processes launched by this dialog. Existing servers are never terminated.</summary>
internal sealed partial class ServerManagerDialog : Form
{
    private readonly string projectRoot;
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private readonly NumericUpDown zone = new() { Minimum = 1, Maximum = 100, Value = 1, Width = 64 };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 95 };
    private readonly Dictionary<string, Process> owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1500 };
    private readonly Dictionary<string, string> logPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> logOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> errorCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBox logOutput = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Label logSummary = new() { AutoSize = true, Text = "로그 파일을 선택하면 최근 오류를 집계합니다." };
    private string? logSelection;
    private bool closing;
    private bool sequenceBusy;
    private bool restartBusy;
    private readonly NumericUpDown shutdownTimeout = new() { Minimum = 5, Maximum = 120, Value = 30, Width = 62 };
    private readonly Button restartSequence = new() { Text = "관리 서버 안전 재시작", AutoSize = true };
    private readonly Button startSequence = new() { Text = "Account → Gateway → Zone 순차 시작", AutoSize = true };
    private readonly HashSet<string> previouslyRunning = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> expectedStops = new(StringComparer.OrdinalIgnoreCase);
    private readonly NumericUpDown accountPort = new() { Minimum = 0, Maximum = 65535, Width = 68 };
    private readonly NumericUpDown gatewayPort = new() { Minimum = 0, Maximum = 65535, Width = 68 };
    private readonly NumericUpDown zonePort = new() { Minimum = 0, Maximum = 65535, Width = 68 };
    private readonly Button clearCrashHold = new() { Text = "장애 재시작 차단 해제", AutoSize = true };
    private readonly Button refreshNow = new() { Text = "전체 프로세스 상태 새로고침", AutoSize = true };

    public ServerManagerDialog(string gameData)
    {
        Text = "게임 서버 관리"; Width = 1050; Height = 680; MinimumSize = new Size(780, 480);
        StartPosition = FormStartPosition.CenterParent;
        projectRoot = FindRoot(gameData) ?? "";
        configuration.Items.AddRange(new object[] { "Release", "Debug" }); configuration.SelectedIndex = 0;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(8), AutoScroll = true };
        var scan = new Button { Text = "경로 검사", AutoSize = true };
        var start = new Button { Text = "선택 서버 실행", AutoSize = true };
        var stop = new Button { Text = "선택 서버 종료", AutoSize = true };
        var stopAll = new Button { Text = "이 창에서 실행한 서버 전체 종료", AutoSize = true };
        var chooseLog = new Button { Text = "선택 서버 로그 파일 지정", AutoSize = true };
        var clearLog = new Button { Text = "로그 표시 지우기", AutoSize = true };
        var logBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(8, 4, 8, 4), AutoScroll = true };
        logBar.Controls.Add(chooseLog); logBar.Controls.Add(clearLog); logBar.Controls.Add(logSummary);
        chooseLog.Click += (_, _) => ChooseLogFile();
        clearLog.Click += (_, _) => logOutput.Clear();
        grid.SelectionChanged += (_, _) => ShowSelectedLog();
        var healthBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(8, 4, 8, 4), AutoScroll = true };
        healthBar.Controls.Add(new Label { Text = "TCP 점검 포트 (0=미설정): Account", AutoSize = true, Padding = new Padding(0, 5, 0, 0) });
        healthBar.Controls.Add(accountPort);
        healthBar.Controls.Add(new Label { Text = "Gateway", AutoSize = true, Padding = new Padding(4, 5, 0, 0) });
        healthBar.Controls.Add(gatewayPort);
        healthBar.Controls.Add(new Label { Text = "Zone", AutoSize = true, Padding = new Padding(4, 5, 0, 0) });
        healthBar.Controls.Add(zonePort);
        var checkHealth = new Button { Text = "TCP 연결 확인", AutoSize = true };
        healthBar.Controls.Add(checkHealth);
        checkHealth.Click += async (_, _) => await CheckHealthAsync();
        bar.Controls.Add(new Label { Text = "구성", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        bar.Controls.Add(configuration);
        bar.Controls.Add(new Label { Text = "종료 대기(초)", AutoSize = true, Padding = new Padding(4, 6, 0, 0) });
        bar.Controls.Add(shutdownTimeout);
        bar.Controls.Add(new Label { Text = "Zone", AutoSize = true, Padding = new Padding(8, 6, 0, 0) });
        bar.Controls.Add(zone); bar.Controls.Add(clearCrashHold); bar.Controls.Add(scan); bar.Controls.Add(refreshNow); bar.Controls.Add(startSequence); bar.Controls.Add(restartSequence); bar.Controls.Add(start); bar.Controls.Add(stop); bar.Controls.Add(stopAll);
        var gatewayAudit = new Button { Text = "Gateway 장애 복구 진단 (읽기 전용)", AutoSize = true };
        bar.Controls.Add(gatewayAudit);
        var packageManager = new Button { Text = "서버 패키지 생성·검증", AutoSize = true };
        bar.Controls.Add(packageManager);
        var operationsAudit = new Button { Text = "GameTool 운영 통합 검사", AutoSize = true };
        bar.Controls.Add(operationsAudit);
        var shutdownHistory = new Button { Text = "서버 종료 이력", AutoSize = true };
        bar.Controls.Add(shutdownHistory);
        var operationsDashboard = new Button { Text = "서버 통합 관제", AutoSize = true };
        bar.Controls.Add(operationsDashboard);
        operationsDashboard.Click += (_, _) => ShowOperationsDashboard();
        shutdownHistory.Click += (_, _) => ShowShutdownHistory();
        operationsAudit.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new GameToolOperationsAuditDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        packageManager.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new ServerPackageManagerDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        gatewayAudit.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new GatewayFailoverAuditDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        grid.Columns.Add("Name", "서버"); grid.Columns.Add("Path", "실행 파일"); grid.Columns.Add("State", "이 창에서 실행한 프로세스");
        grid.Columns.Add("Observed", "전체 실행 상태 (읽기 전용)");
        grid.Columns.Add("Health", "TCP 점검");
        grid.Columns.Add("Cpu", "CPU (%)"); grid.Columns.Add("Memory", "메모리 (MB)");
        grid.Columns["Name"]!.FillWeight = 18; grid.Columns["Path"]!.FillWeight = 48; grid.Columns["State"]!.FillWeight = 24; grid.Columns["Observed"]!.FillWeight = 28; grid.Columns["Health"]!.FillWeight = 18; grid.Columns["Cpu"]!.FillWeight = 12; grid.Columns["Memory"]!.FillWeight = 15;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 320 };
        split.Panel1.Controls.Add(grid);
        var logTabs = new TabControl { Dock = DockStyle.Fill };
        var operationsTab = new TabPage("운영 로그");
        var serverLogTab = new TabPage("서버 파일 로그 (읽기 전용)");
        operationsTab.Controls.Add(output);
        serverLogTab.Controls.Add(logOutput);
        logTabs.TabPages.Add(operationsTab);
        logTabs.TabPages.Add(serverLogTab);
        split.Panel2.Controls.Add(logTabs);
        var header = new Label { Dock = DockStyle.Top, Height = 46, Padding = new Padding(10), Text = "전체 실행 상태는 실행 파일 경로 기준 조회 전용입니다. Zone ID는 구별할 수 없습니다. 이 창에서 실행한 서버만 종료할 수 있습니다." };
        Controls.Add(split); Controls.Add(header); Controls.Add(logBar); Controls.Add(healthBar); Controls.Add(bar);
        clearCrashHold.Click += (_, _) => AcknowledgeCrashHold();
        scan.Click += (_, _) => Scan();
        refreshNow.Click += (_, _) => UpdateStates();
        configuration.SelectedIndexChanged += (_, _) => Scan();
        zone.ValueChanged += (_, _) => Scan();
        start.Click += (_, _) => StartSelected();
        startSequence.Click += async (_, _) => await StartSequenceAsync();
        restartSequence.Click += async (_, _) => await RestartSequenceAsync();
        stop.Click += async (_, _) => await StopSelectedAsync();
        stopAll.Click += async (_, _) => await StopAllAsync();
        refresh.Tick += async (_, _) =>
        {
            UpdateStates();
            PollLogFiles();
            if ((DateTime.UtcNow - lastHealthCheck).TotalSeconds >= 6)
                await CheckHealthAsync();
        };
        refresh.Start();
        FormClosing += (_, e) =>
        {
            if (owned.Values.Any(p => !HasExited(p)))
            {
                var result = MessageBox.Show(this, "이 창에서 실행한 서버가 남아 있습니다. 창을 닫아도 서버는 실행 상태로 유지됩니다. 계속하시겠습니까?", "서버 실행 중", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (result != DialogResult.Yes) { e.Cancel = true; return; }
            }
            closing = true; refresh.Stop();
        };
        LoadCrashHolds();
        Scan();
    }

    private void ChooseLogFile()
    {
        var key = SelectedKey();
        if (key == null) { MessageBox.Show(this, "서버를 먼저 선택하세요."); return; }
        using var dialog = new OpenFileDialog { Title = $"{key} 로그 파일 선택", Filter = "로그 파일 (*.log;*.txt)|*.log;*.txt|모든 파일 (*.*)|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        logPaths[key] = dialog.FileName;
        logOffsets[key] = 0;
        errorCounts[key] = 0;
        logSelection = key;
        logOutput.Clear();
        PollLogFiles();
    }

    private void ShowSelectedLog()
    {
        var key = SelectedKey();
        if (key == logSelection) return;
        logSelection = key;
        logOutput.Clear();
        if (key != null && logPaths.TryGetValue(key, out var path))
            logOutput.AppendText($"연결된 로그: {path}{Environment.NewLine}새로 기록되는 내용만 표시합니다.{Environment.NewLine}");
        UpdateLogSummary();
    }

    // Read only newly appended UTF-8 log bytes. Limit reads per tick to avoid UI stalls.
    private void PollLogFiles()
    {
        foreach (var entry in logPaths.ToArray())
        {
            try
            {
                using var stream = new FileStream(entry.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long offset = logOffsets.GetValueOrDefault(entry.Key);
                if (stream.Length < offset) { offset = 0; errorCounts[entry.Key] = 0; }
                if (stream.Length - offset > 256 * 1024) offset = stream.Length - 256 * 1024;
                stream.Position = offset;
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                string text = reader.ReadToEnd();
                logOffsets[entry.Key] = stream.Position;
                if (text.Length == 0) continue;
                int errors = text.Split('\n').Count(line => line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Exception", StringComparison.OrdinalIgnoreCase));
                errorCounts[entry.Key] = errorCounts.GetValueOrDefault(entry.Key) + errors;
                if (entry.Key == logSelection)
                {
                    logOutput.AppendText(text);
                    if (logOutput.TextLength > 200000) logOutput.Text = logOutput.Text[^100000..];
                    logOutput.SelectionStart = logOutput.TextLength;
                    logOutput.ScrollToCaret();
                }
            }
            catch (IOException) { /* log rotation or temporary lock; retry next tick */ }
            catch (UnauthorizedAccessException) { /* inaccessible file; do not interrupt monitoring */ }
        }
        UpdateLogSummary();
    }

    private void UpdateLogSummary()
    {
        var key = logSelection;
        logSummary.Text = key == null ? "서버를 선택하세요" :
            !logPaths.ContainsKey(key) ? $"{key}: 로그 파일 미지정" :
            $"{key}: 오류 후보 {errorCounts.GetValueOrDefault(key)}줄 (파일 지정 이후)";
    }

    private static string? FindRoot(string gameData)
    {
        foreach (var initial in new[] { gameData, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(initial)) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(initial));
            for (int i = 0; dir != null && i < 9; i++, dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "GameServer")) && Directory.Exists(Path.Combine(dir.FullName, "GameTool"))) return dir.FullName;
        }
        return null;
    }

    private string Executable(string server)
    {
        if (projectRoot.Length == 0) return "프로젝트 루트를 찾지 못했습니다";
        string folder = server switch { "Account" => "AccountServer", "Gateway" => "GatewayServer", _ => "ZoneServer" };
        string exe = server switch { "Account" => "Game.AccountServer.exe", "Gateway" => "Game.GatewayServer.exe", _ => "Game.ZoneServer.exe" };
        string root = Path.Combine(projectRoot, "GameServer", folder);
        string cfg = configuration.SelectedItem?.ToString() ?? "Release";
        string[] candidates = { Path.Combine(root, "Bin", cfg, exe), Path.Combine(root, "bin", cfg, "net8.0", exe), Path.Combine(root, "bin", cfg, "net8.0-windows", exe) };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private string Key(string server) => server == "Zone" ? "Zone " + zone.Value : server;
    private void Scan()
    {
        var selected = grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Cells[0].Value?.ToString() : null;
        grid.Rows.Clear();
        foreach (var server in new[] { "Account", "Gateway", "Zone" })
        {
            var key = Key(server);
            int index = grid.Rows.Add(key, Executable(server), "-", "-");
            if (key == selected) grid.Rows[index].Selected = true;
        }
        UpdateStates();
        if (projectRoot.Length == 0) Log("프로젝트 루트 확인 실패: GameData 또는 실행 폴더가 저장소 내부인지 확인하세요.");
    }

    private void UpdateStates()
    {
        Dictionary<string, List<(int Pid, double Cpu, double MemoryMb)>> observed;
        try { observed = GetObservedProcesses(); }
        catch (Exception ex) { Log($"프로세스 상태 조회 실패: {ex.Message}"); return; }
        foreach (DataGridViewRow row in grid.Rows)
        {
            var key = row.Cells[0].Value?.ToString() ?? "";
            row.Cells[2].Value = owned.TryGetValue(key, out var process) ? (HasExited(process) ? "종료됨" : $"실행 중 (PID {process.Id})") : "관리 대상 아님";
            var path = row.Cells[1].Value?.ToString() ?? "";
            row.Cells[3].Value = observed.TryGetValue(path, out var metrics) ? $"실행 중: {string.Join(", ", metrics.Select(x => x.Pid))}" : "확인된 프로세스 없음";
            bool running = metrics != null && metrics.Count > 0;
            if (owned.TryGetValue(key, out var ownedProcess) && HasExited(ownedProcess) && previouslyRunning.Contains(key) && !expectedStops.Contains(key))
            {
                RecordUnexpectedExit(key, ownedProcess);
                Log($"경고: {key} (PID {ownedProcess.Id}) 프로세스가 예기치 않게 종료되었습니다. 수동 확인 전 재시작을 차단합니다.");
                previouslyRunning.Remove(key);
            }
            else if (owned.TryGetValue(key, out ownedProcess) && !HasExited(ownedProcess))
            {
                previouslyRunning.Add(key);
            }
            if (!running) row.Cells[4].Value = "프로세스 없음";
            else if (GetHealthPort(key) == 0) row.Cells[4].Value = "포트 미설정";
            row.Cells[5].Value = metrics != null && metrics.Count > 0 ? $"{metrics.Sum(x => x.Cpu):F1}" : "-";
            row.Cells[6].Value = metrics != null && metrics.Count > 0 ? $"{metrics.Sum(x => x.MemoryMb):F1}" : "-";
        }
    }
    private static bool HasExited(Process p) { try { return p.HasExited; } catch { return true; } }
    private void Log(string line)
    {
        if (closing || IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(new Action(() => Log(line))); } catch (InvalidOperationException) { } return; }
        output.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }
    private string? SelectedKey() => grid.SelectedRows.Count == 0 ? null : grid.SelectedRows[0].Cells[0].Value?.ToString();
}
