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
    private readonly RichTextBox output = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = RichTextBoxScrollBars.Vertical };
    private readonly NumericUpDown zone = new() { Minimum = 1, Maximum = 100, Value = 1, Width = 64 };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 95 };
    private readonly Dictionary<string, Process> owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1500 };
    private readonly Dictionary<string, string> logPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> logOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> errorCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly RichTextBox logOutput = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = RichTextBoxScrollBars.Both, WordWrap = false };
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

    public ServerManagerDialog(string gameData) : this(gameData, null)
    {
    }

    public ServerManagerDialog(string gameData, string? repositoryRoot)
    {
        Text = "게임 서버 관리"; Width = 1180; Height = 760; MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterParent;
        projectRoot = FindRoot(gameData) ?? repositoryRoot ?? "";
        configuration.Items.AddRange(new object[] { "Release", "Debug" }); configuration.SelectedIndex = 0;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(8), AutoScroll = true };
        var scan = new Button { Text = "경로 검사", AutoSize = true };
        var start = new Button { Text = "선택 서버 실행", AutoSize = true };
        var stop = new Button { Text = "선택 서버 종료", AutoSize = true };
        var stopAll = new Button { Text = "이 창에서 실행한 서버 전체 종료", AutoSize = true };
        var startAccountStack = new Button { Text = "계정 서버 스택 시작 (별도 콘솔)", AutoSize = true };
        var forceStop = new Button { Text = "로컬 게임 프로세스 강제 종료 (주의)", AutoSize = true };
        var chooseLog = new Button { Text = "선택 서버 로그 파일 지정", AutoSize = true };
        var clearLog = new Button { Text = "선택 로그 표시 지우기", AutoSize = true };
        var clearAllLogs = new Button { Text = "전체 로그창 지우기", AutoSize = true };
        var logBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(8, 4, 8, 4), AutoScroll = true };
        logBar.Controls.Add(chooseLog); logBar.Controls.Add(clearLog); logBar.Controls.Add(clearAllLogs); logBar.Controls.Add(logSummary);
        chooseLog.Click += (_, _) => ChooseLogFile();
        clearLog.Click += (_, _) => logOutput.Clear();
        clearAllLogs.Click += (_, _) => { output.Clear(); logOutput.Clear(); };
        grid.SelectionChanged += (_, _) => ShowSelectedLog();
        var healthBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(8, 4, 8, 4), AutoScroll = true };
        healthBar.Controls.Add(new Label { Text = "Account", AutoSize = true, Padding = new Padding(0, 5, 0, 0) });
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
        var discover = new Button { Text = "Zone ID·TCP 포트 자동 탐지", AutoSize = true };
        bar.Controls.Add(discover);
        discover.Click += async (_, _) => await DiscoverServerIdentityAndPortsAsync(discover);
        var shutdownHistory = new Button { Text = "서버 종료 이력", AutoSize = true };
        bar.Controls.Add(shutdownHistory);
        var operationsDashboard = new Button { Text = "서버 통합 관제 (프로세스·TCP·Redis)", AutoSize = true };
        bar.Controls.Add(operationsDashboard);
        operationsDashboard.Click += (_, _) => ShowOperationsDashboard();
        shutdownHistory.Click += (_, _) => ShowShutdownHistory();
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
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            SplitterWidth = 7, Panel1MinSize = 150, Panel2MinSize = 150
        };
        // Set splitter after layout, not before the container has a valid height.
        Shown += (_, _) =>
        {
            int available = split.ClientSize.Height - split.SplitterWidth;
            if (available >= split.Panel1MinSize + split.Panel2MinSize)
            {
                int preferred = (int)(available * 0.48);
                split.SplitterDistance = Math.Clamp(preferred,
                    split.Panel1MinSize, available - split.Panel2MinSize);
            }
        };
        split.Panel1.Controls.Add(grid);
        var logTabs = new TabControl { Dock = DockStyle.Fill };
        var operationsTab = new TabPage("운영 로그");
        var serverLogTab = new TabPage("서버 파일 로그 (읽기 전용)");
        operationsTab.Controls.Add(output);
        serverLogTab.Controls.Add(logOutput);
        logTabs.TabPages.Add(operationsTab);
        logTabs.TabPages.Add(serverLogTab);
        split.Panel2.Controls.Add(logTabs);
        // Keep logs legible when a user resizes the window or the splitter.
        output.Font = new Font("Consolas", 9F);
        logOutput.Font = new Font("Consolas", 9F);
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(207, 226, 244);
        grid.DefaultCellStyle.SelectionForeColor = Color.FromArgb(27, 42, 60);
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(246, 249, 253);
        var header = new Label { Dock = DockStyle.Top, Height = 46, Padding = new Padding(10), Text = "Zone ID·TCP 포트 자동 탐지 버튼으로 실행 인수와 서버 설정을 조회합니다. 외부 프로세스는 종료하지 않습니다." };
        // Keep actions in short, labeled rows instead of one dense toolbar.
        // Existing controls are reparented; no server action or safety handler is replaced.
        var actionTabs = new TabControl { Dock = DockStyle.Top, Height = 172 };
        var commonTab = new TabPage("서버 제어");
        var operationsTabPage = new TabPage("진단·관제");
        actionTabs.TabPages.AddRange(new[] { commonTab, operationsTabPage });

        FlowLayoutPanel ActionRow(params Control[] controls)
        {
            var panel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false,
                Padding = new Padding(6, 3, 6, 2), Margin = Padding.Empty
            };
            foreach (var control in controls)
            {
                control.Margin = new Padding(3, 3, 5, 3);
                if (control is Button button)
                {
                    button.AutoSize = true;
                    button.MinimumSize = new Size(0, 27);
                    button.TextAlign = ContentAlignment.MiddleCenter;
                }
                panel.Controls.Add(control);
            }
            // FlowLayoutPanel normally aligns controls to the top. Center the entire
            // control row vertically as the tab or window is resized.
            void CenterControlsVertically(object? sender, EventArgs args)
            {
                int contentHeight = 0;
                foreach (Control control in panel.Controls)
                    contentHeight = Math.Max(contentHeight,
                        control.Height + control.Margin.Top + control.Margin.Bottom);
                int top = Math.Max(3, (panel.ClientSize.Height - contentHeight) / 2);
                if (panel.Padding.Top != top)
                    panel.Padding = new Padding(6, top, 6, 2);
            }
            panel.SizeChanged += CenterControlsVertically;
            panel.Layout += (_, _) => CenterControlsVertically(panel, EventArgs.Empty);
            return panel;
        }

        TableLayoutPanel ActionLayout(TabPage tab, params (string title, Control[] controls)[] sections)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = sections.Length,
                Margin = Padding.Empty, Padding = new Padding(3), AutoScroll = false
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var section in sections)
            {
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / sections.Length));
                var title = new Label
                {
                    Text = section.title, Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleCenter,
                    ForeColor = Color.FromArgb(60, 80, 106),
                    Font = new Font(Font, FontStyle.Bold),
                    Padding = Padding.Empty
                };
                int rowIndex = layout.RowCount == 0 ? 0 : layout.Controls.Count / 2;
                layout.Controls.Add(title, 0, rowIndex);
                layout.Controls.Add(ActionRow(section.controls), 1, rowIndex);
            }
            tab.Controls.Add(layout);
            return layout;
        }

        ActionLayout(commonTab,
            ("서버 시작", new Control[] { startSequence, start, restartSequence }),
            ("서버 종료", new Control[] { stop, stopAll }),
            ("실행 설정", new Control[]
            {
                new Label { Text = "구성", AutoSize = true, Padding = new Padding(0, 7, 0, 0) },
                configuration,
                new Label { Text = "Zone", AutoSize = true, Padding = new Padding(0, 7, 0, 0) },
                zone,
                new Label { Text = "종료 대기(초)", AutoSize = true, Padding = new Padding(0, 7, 0, 0) },
                shutdownTimeout, clearCrashHold
            }));
        // Put TCP controls in the same two-column action layout as the other
        // diagnostics. Reparent the existing controls; their event handlers stay intact.
        // A zero port means not configured, as indicated by the tooltip below.
        var tcpControls = healthBar.Controls.Cast<Control>().ToArray();
        accountPort.AccessibleDescription = "0 = 미설정";
        gatewayPort.AccessibleDescription = "0 = 미설정";
        zonePort.AccessibleDescription = "0 = 미설정";
        var tcpPortHint = new ToolTip();
        tcpPortHint.SetToolTip(accountPort, "0 = 미설정");
        tcpPortHint.SetToolTip(gatewayPort, "0 = 미설정");
        tcpPortHint.SetToolTip(zonePort, "0 = 미설정");
        ActionLayout(operationsTabPage,
            ("상태 확인", new Control[] { refreshNow, scan, discover }),
            ("서버 진단", new Control[] { gatewayAudit, operationsDashboard, shutdownHistory }),
            ("TCP 점검", tcpControls));
        startSequence.Text = "전체 순차 시작 (Account → Gateway → Zone)";
        restartSequence.Text = "관리 서버 안전 재시작";
        stopAll.Text = "이 창에서 시작한 서버 모두 종료";
        refreshNow.Text = "실행 상태 새로고침";
        scan.Text = "실행 파일 경로 검사";
        discover.Text = "Zone ID·포트 자동 탐지";
        clearCrashHold.Text = "재시작 차단 해제";
        header.Height = 32;
        header.Text = "이 창에서 시작: 직접 실행한 서버만 종료 가능   |   실행 상태: 외부 실행 서버도 조회 (읽기 전용)   |   외부 서버 종료는 별도 확인 필요";
        header.TextAlign = ContentAlignment.MiddleLeft;
        header.Padding = new Padding(12, 0, 8, 0);
        // Give the grid usable widths; paths are available in tooltips.
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        grid.RowHeadersWidth = 24;
        grid.RowTemplate.Height = 27;
        grid.ColumnHeadersHeight = 31;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.Columns["Name"]!.Width = 105;
        grid.Columns["Path"]!.Width = 300;
        grid.Columns["State"]!.Width = 175;
        grid.Columns["Observed"]!.Width = 270;
        grid.Columns["Health"]!.Width = 135;
        grid.Columns["Cpu"]!.Width = 85;
        grid.Columns["Memory"]!.Width = 110;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.Columns["Path"]!.MinimumWidth = 220;
        grid.Columns["Observed"]!.MinimumWidth = 200;
        grid.Columns["Name"]!.MinimumWidth = 85;
        grid.ShowCellToolTips = true;
        grid.AllowUserToResizeColumns = true;
        grid.AllowUserToOrderColumns = true;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        grid.Columns["State"]!.HeaderText = "이 창에서 시작";
        grid.Columns["Observed"]!.HeaderText = "실행 상태 (읽기 전용)";
        grid.Columns["Path"]!.HeaderText = "실행 파일 경로";
        grid.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var cell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
            e.ToolTipText = cell.Value?.ToString() ?? string.Empty;
        };
        grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            if (grid.Columns[e.ColumnIndex].Name == "Observed"
                && e.Value is string status
                && e.CellStyle is { } cellStyle)
            {
                cellStyle.ForeColor = status.Contains("미확인", StringComparison.Ordinal)
                    ? Color.FromArgb(155, 97, 28)
                    : status.Contains("실행 중", StringComparison.Ordinal)
                        ? Color.FromArgb(35, 110, 80)
                        : Color.FromArgb(38, 52, 69);
            }
        };
        Controls.Add(split); Controls.Add(header); Controls.Add(logBar);
        Controls.Add(actionTabs);
        clearCrashHold.Click += (_, _) => AcknowledgeCrashHold();
        scan.Click += (_, _) => Scan();
        refreshNow.Click += async (_, _) => await DiscoverServerIdentityAndPortsAsync(discover);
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
        // Resolve Zone IDs automatically when the manager is first displayed.
        // An unavailable command line remains explicitly unverified.
        Shown += async (_, _) => await DiscoverServerIdentityAndPortsAsync(discover);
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
            AppendColoredLog(logOutput, $"연결된 로그: {path}{Environment.NewLine}새로 기록되는 내용만 표시합니다.{Environment.NewLine}");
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
                    AppendColoredLog(logOutput, text);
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
        // Match Start-AccountStack.ps1 Resolve-Exe order. Keep framework-specific
        // outputs for manual builds; the shared Bin folder is the first choice.
        string[] candidates = {
            Path.Combine(projectRoot, "GameServer", "Bin", cfg, exe),
            Path.Combine(root, "bin", cfg, exe),
            Path.Combine(root, "Bin", cfg, exe),
            Path.Combine(root, "bin", cfg, "net8.0", exe),
            Path.Combine(root, "bin", cfg, "net8.0-windows", exe)
        };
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
        processObservations.Clear();
        Dictionary<string, List<(int Pid, double? Cpu, double MemoryMb)>> observed;
        try { observed = GetObservedProcesses(); }
        catch (Exception ex) { Log($"프로세스 상태 조회 실패: {ex.Message}");
            foreach (DataGridViewRow row in grid.Rows) { row.Cells[3].Value = "프로세스 조회 실패"; row.Cells[5].Value = "-"; row.Cells[6].Value = "-"; }
            return; }
        foreach (DataGridViewRow row in grid.Rows)
        {
            var key = row.Cells[0].Value?.ToString() ?? "";
            row.Cells[2].Value = owned.TryGetValue(key, out var process) ? (HasExited(process) ? "종료됨" : $"실행 중 (PID {process.Id})") : "관리 대상 아님";
            var path = row.Cells[1].Value?.ToString() ?? "";
            // Exact-path matches are trusted for safety checks. Other builds are shown
            // separately as candidates, never treated as owned or used for stopping.
            bool exactMatch = observed.TryGetValue(path, out var metrics) && metrics.Count > 0;
            if (key.StartsWith("Zone ", StringComparison.Ordinal) && metrics != null)
            {
                metrics = metrics.Where(x => TryGetDetectedZoneId(x.Pid, out var id)
                    && id == (int)zone.Value).ToList();
                exactMatch = metrics.Count > 0;
            }
            // Unowned candidates are observational only. Never add them to `owned`.
            // In particular, an executable name alone cannot identify a Zone ID.
            var visibleMetrics = metrics ?? new List<(int Pid, double? Cpu, double MemoryMb)>();
            bool queryFailed = false;
            bool candidateFound = false;
            int[] observedCandidatePids = Array.Empty<int>();
            if (exactMatch)
                row.Cells[3].Value = key.StartsWith("Zone ", StringComparison.Ordinal)
                    ? (visibleMetrics.All(x => TryGetDetectedZoneId(x.Pid, out var zid) && zid == (int)zone.Value)
                        ? $"실행 중 · Zone {zone.Value} 확인: " : "실행 중 · 경로 일치, Zone ID 확인 필요: ")
                        + string.Join(", ", visibleMetrics.Select(x => x.Pid))
                    : $"실행 중: {string.Join(", ", visibleMetrics.Select(x => x.Pid))}";
            else
            {
                string serverName = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Game.ZoneServer"
                    : key == "Account" ? "Game.AccountServer" : "Game.GatewayServer";
                try
                {
                    var candidates = Process.GetProcessesByName(serverName);
                    try
                    {
                        var ids = new List<int>();
                        foreach (var candidate in candidates)
                        {
                            try
                            {
                                if (candidate.HasExited) continue;
                                if (key.StartsWith("Zone ", StringComparison.Ordinal)
                                    && TryGetDetectedZoneId(candidate.Id, out var detectedId)
                                    && detectedId != (int)zone.Value) continue;
                                ids.Add(candidate.Id);
                                // Read-only resource sampling. The process is NOT a managed server.
                                visibleMetrics.Add((candidate.Id, null,
                                    candidate.WorkingSet64 / (1024.0 * 1024.0)));
                            }
                            catch (System.ComponentModel.Win32Exception) { }
                            catch (InvalidOperationException) { }
                        }
                        candidateFound = ids.Count > 0;
                        observedCandidatePids = ids.Distinct().ToArray();
                        row.Cells[3].Value = !candidateFound ? "확인된 프로세스 없음"
                            : key.StartsWith("Zone ", StringComparison.Ordinal)
                                ? $"ZoneServer 실행 중 · " + (ids.All(id => TryGetDetectedZoneId(id, out var zid) && zid == (int)zone.Value)
                                    ? $"Zone {zone.Value} 인수 확인 · 경로 미확인: " : "Zone ID/경로 확인 필요: ") + string.Join(", ", ids)
                                : $"프로세스 실행 중 · 경로 확인 필요: {string.Join(", ", ids)}";
                    }
                    finally { foreach (var candidate in candidates) candidate.Dispose(); }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    queryFailed = true; row.Cells[3].Value = "프로세스 조회 권한 없음";
                }
                catch (InvalidOperationException)
                {
                    queryFailed = true; row.Cells[3].Value = "프로세스 조회 실패";
                }
            }
            processObservations[key] = new ProcessObservation(
                exactMatch ? visibleMetrics.Select(x => x.Pid).Distinct().ToArray() : Array.Empty<int>(),
                observedCandidatePids, queryFailed);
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
            int currentPort = GetHealthPort(key);
            if (currentPort == 0) row.Cells[4].Value = "포트 미설정";
            else if (tcpSamples.TryGetValue(key, out var tcp) && tcp.Port == currentPort)
                row.Cells[4].Value = tcp.State + (DateTime.UtcNow - tcp.CheckedUtc > TimeSpan.FromSeconds(15) ? " (이전 관측)" : "");
            else row.Cells[4].Value = "미점검";
            row.Cells[5].Value = exactMatch && visibleMetrics.Count > 0 && visibleMetrics.All(x => x.Cpu.HasValue) ? $"{visibleMetrics.Sum(x => x.Cpu!.Value):F1}" : (exactMatch || candidateFound) ? "미측정" : "-";
            row.Cells[6].Value = visibleMetrics.Count > 0 ? $"{visibleMetrics.Sum(x => x.MemoryMb):F1}" : "-";
        }
    }
    private static bool HasExited(Process p) { try { return p.HasExited; } catch { return true; } }
    private void Log(string line)
    {
        if (closing || IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(new Action(() => Log(line))); } catch (InvalidOperationException) { } return; }
        AppendColoredLog(output, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }
    // Color each complete or partial line without changing the underlying server log files.
    private static void AppendColoredLog(RichTextBox target, string text)
    {
        if (text.Length == 0) return;
        target.SuspendLayout();
        try
        {
            int position = 0;
            while (position < text.Length)
            {
                int newline = text.IndexOf('\n', position);
                int end = newline < 0 ? text.Length : newline + 1;
                string line = text.Substring(position, end - position);
                target.SelectionStart = target.TextLength;
                target.SelectionLength = 0;
                target.SelectionColor = GetLogColor(line);
                target.AppendText(line);
                position = end;
            }
            // Bound UI memory while retaining colored formatting for the remaining lines.
            if (target.TextLength > 200000)
            {
                target.Select(0, target.TextLength - 100000);
                target.SelectedText = string.Empty;
            }
            target.SelectionStart = target.TextLength;
            target.SelectionLength = 0;
            target.SelectionColor = target.ForeColor;
            target.ScrollToCaret();
        }
        finally { target.ResumeLayout(); }
    }

    private static Color GetLogColor(string line)
    {
        if (ContainsLogTerm(line, "ERROR", "FATAL", "EXCEPTION", "오류", "실패", "비정상", "중단"))
            return Color.FromArgb(205, 48, 48);
        if (ContainsLogTerm(line, "WARN", "WARNING", "경고", "주의", "시간 초과", "미확인", "차단", "없음"))
            return Color.FromArgb(190, 110, 10);
        if (ContainsLogTerm(line, "SUCCESS", "정상", "완료", "성공", "통과", "확인"))
            return Color.FromArgb(20, 130, 75);
        if (ContainsLogTerm(line, "INFO", "알림", "시작", "실행", "연결"))
            return Color.FromArgb(35, 105, 190);
        return SystemColors.WindowText;
    }

    private static bool ContainsLogTerm(string line, params string[] terms)
    {
        foreach (string term in terms)
            if (line.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private string? SelectedKey() => grid.SelectedRows.Count == 0 ? null : grid.SelectedRows[0].Cells[0].Value?.ToString();
}
