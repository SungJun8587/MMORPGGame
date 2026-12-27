using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Runs the GT55 static audit, optionally its tests/build. Never starts or stops game servers.</summary>
internal sealed class GameToolOperationsAuditDialog : Form
{
    private readonly string repositoryRoot;
    private readonly CheckBox gatewayTests = new() { Text = "Gateway Python 테스트 포함", AutoSize = true };
    private readonly CheckBox runBuild = new() { Text = "빌드 검사 포함", AutoSize = true };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    private readonly ComboBox timeoutSelection = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 112 };
    private readonly Label timeoutLabel = new() { Text = "최대 실행 시간", AutoSize = true, Margin = new Padding(8, 8, 2, 0) };
    private readonly Button execute = new() { Text = "통합 검사 실행", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly Button save = new() { Text = "결과 저장...", AutoSize = true, Enabled = false };
    private readonly Button compare = new() { Text = "이전 단계 상태 비교...", AutoSize = true };
    private readonly Button history = new() { Text = "검사 이력...", AutoSize = true };
    private readonly Button trends = new() { Text = "검사 추세 분석...", AutoSize = true };
    private static string HistoryDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "OperationsAudit", "History");
    private readonly Label comparison = new() { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8), AutoEllipsis = true, Text = "이전 결과: 비교하지 않음" };
    private readonly TextBox issueComparison = new() { Dock = DockStyle.Top, Height = 88, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = true, Text = "오류 항목 비교: 이전 검사 결과를 선택하세요." };
    private string? previousReportPath;
    private AuditSnapshot? previousSnapshot;
    private AuditSnapshot? currentSnapshot;
    private readonly Label status = new() { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8), Text = "검사 대기" };
    private string? lastReport;
    private string? lastJsonReport;
    private readonly Label staticResult = MakeResultLabel("정적 검사: 대기");
    private readonly Label gatewayResult = MakeResultLabel("Gateway 테스트: 대기");
    private readonly Label buildResult = MakeResultLabel("빌드 검사: 대기");
    private static Label MakeResultLabel(string title) => new()
    {
        Text = title, Dock = DockStyle.Fill, AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0),
        BorderStyle = BorderStyle.FixedSingle
    };
    private static string NormalizeState(string state) => state switch
    {
        "통과" => "PASS", "실패" => "FAIL", "미선택" => "SKIPPED",
        "취소/미실행" => "CANCELLED", _ => "UNKNOWN"
    };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true };
    private CancellationTokenSource? running;
    private bool closeRequested;

    internal GameToolOperationsAuditDialog(string root)
    {
        repositoryRoot = Path.GetFullPath(root);
        Text = "GameTool | 서버 운영 통합 검사";
        Width = 1020; Height = 630; MinimumSize = new Size(760, 440);
        StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Release", "Debug" });
        configuration.SelectedIndex = 0;
        timeoutSelection.Items.AddRange(new object[] { "10분", "30분", "60분", "제한 없음" });
        timeoutSelection.SelectedIndex = 1;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 50, Padding = new Padding(8), AutoScroll = true };
        bar.Controls.AddRange(new Control[] { gatewayTests, runBuild, configuration, timeoutLabel, timeoutSelection, execute, cancel, save, compare, history, trends });
        var description = new Label
        {
            Dock = DockStyle.Top, Height = 55, Padding = new Padding(10),
            Text = "정적 참조 및 파일 검사를 실행합니다. 선택 시 Gateway 테스트 또는 실제 빌드가 수행됩니다.\n" +
                   "서버 실행·종료, 데이터베이스 장애 전환, 배포 게시 작업은 수행하지 않습니다."
        };
        var resultGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 46, ColumnCount = 3, RowCount = 1,
            Padding = new Padding(8, 2, 8, 2)
        };
        resultGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
        resultGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
        resultGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
        resultGrid.Controls.Add(staticResult, 0, 0);
        resultGrid.Controls.Add(gatewayResult, 1, 0);
        resultGrid.Controls.Add(buildResult, 2, 0);
        Controls.Add(output); Controls.Add(issueComparison); Controls.Add(status); Controls.Add(comparison); Controls.Add(resultGrid); Controls.Add(description); Controls.Add(bar);
        execute.Click += async (_, _) => await ExecuteAsync();
        cancel.Click += (_, _) => running?.Cancel();
        save.Click += (_, _) => SaveReport();
        compare.Click += (_, _) => CompareWithPrevious();
        history.Click += (_, _) => ShowHistory();
        trends.Click += (_, _) => ShowTrends();
        FormClosing += (_, e) =>
        {
            if (running != null) { closeRequested = true; e.Cancel = true; running.Cancel(); }
        };
        StudioTheme.Apply(this);
    }

    private async Task ExecuteAsync()
    {
        if (running != null) return;
        string script = Path.Combine(repositoryRoot, "GameTool", "Scripts", "Tool", "Tests", "Test-GameToolOperations.ps1");
        if (!File.Exists(script))
        {
            MessageBox.Show(this, "운영 검사 스크립트를 찾지 못했습니다. GT55A 패치를 먼저 적용하세요.\n" + script);
            return;
        }
        var args = new List<string>
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-RepositoryRoot", repositoryRoot
        };
        if (gatewayTests.Checked) args.Add("-RunGatewayTests");
        if (runBuild.Checked)
        {
            args.Add("-RunBuild");
            args.Add("-Configuration");
            args.Add(configuration.SelectedItem?.ToString() ?? "Release");
        }
        bool requestedGateway = gatewayTests.Checked;
        bool requestedBuild = runBuild.Checked;
        string requestedConfiguration = configuration.SelectedItem?.ToString() ?? "Release";
        DateTime startedAt = DateTime.Now;
        int? timeoutMinutes = timeoutSelection.SelectedIndex switch { 0 => 10, 1 => 30, 2 => 60, _ => null };
        bool timedOut = false;
        string outcome = "실행 오류";
        int? exitCode = null;
        running = new CancellationTokenSource();
        if (timeoutMinutes.HasValue) running.CancelAfter(TimeSpan.FromMinutes(timeoutMinutes.Value));
        lastReport = null; lastJsonReport = null; currentSnapshot = null; save.Enabled = false;
        comparison.Text = previousSnapshot == null ? "이전 결과: 비교하지 않음" : "이전 결과: 검사 완료 후 자동 비교";
        issueComparison.Text = previousSnapshot == null ? "오류 항목 비교: 이전 결과 없음" : "오류 항목 비교: 검사 완료 후 자동 비교";
        status.Text = "검사 실행 중...";
        staticResult.Text = "정적 검사: 실행 중";
        gatewayResult.Text = requestedGateway ? "Gateway 테스트: 대기" : "Gateway 테스트: 미선택";
        buildResult.Text = requestedBuild ? "빌드 검사: 대기" : "빌드 검사: 미선택";
        execute.Enabled = false; gatewayTests.Enabled = false; runBuild.Enabled = false;
        configuration.Enabled = false; timeoutSelection.Enabled = false; cancel.Enabled = true;
        output.Clear();
        try
        {
            var result = await ToolExecutionService.RunAsync("powershell.exe", args, repositoryRoot, running.Token);
            exitCode = result.ExitCode;
            outcome = result.ExitCode == 0 ? "성공" : "실패";
            if (!IsDisposed)
            {
                output.AppendText(FormatProcessOutput(result.StandardOutput));
                if (!string.IsNullOrWhiteSpace(result.StandardError))
                    output.AppendText(FormatProcessOutput(result.StandardError));
                output.AppendText(Environment.NewLine + "종료 코드: " + result.ExitCode + Environment.NewLine);
                output.AppendText(result.ExitCode == 0 ? "[PASS] 통합 검사 완료" + Environment.NewLine : "[FAIL] 통합 검사 실패" + Environment.NewLine);
            }
        }
        catch (OperationCanceledException)
        {
            timedOut = timeoutMinutes.HasValue && DateTime.Now - startedAt >= TimeSpan.FromMinutes(timeoutMinutes.Value) - TimeSpan.FromSeconds(2) && !closeRequested;
            outcome = timedOut ? "시간 초과" : "취소";
            if (!IsDisposed) output.AppendText((timedOut ? "[WARN] 검사 제한 시간을 초과하여 프로세스를 종료했습니다." : "[WARN] 사용자 요청으로 검사를 취소했습니다.") + Environment.NewLine);
        }
        catch (Exception ex)
        {
            outcome = "실행 오류";
            if (!IsDisposed) output.AppendText("[ERROR] 검사 실행 오류: " + ex.Message + Environment.NewLine);
        }
        finally
        {
            string log = output.Text;
            string staticState = outcome is "취소" or "시간 초과" ? "취소/미실행" : PhaseState(log, "[PASS] GT55 operational integration static audit.", "[FAIL]", outcome);
            string gatewayState = requestedGateway ? (outcome is "취소" or "시간 초과" ? "취소/미실행" : PhaseState(log, "[PASS] Gateway diagnostic Python tests.", "Gateway tests failed", outcome)) : "미선택";
            string buildState = requestedBuild ? (outcome is "취소" or "시간 초과" ? "취소/미실행" : PhaseState(log, "[PASS] GameTool build check.", "GameTool build check failed", outcome)) : "미선택";
            staticResult.Text = $"정적 검사: {staticState}";
            gatewayResult.Text = $"Gateway 테스트: {gatewayState}";
            buildResult.Text = $"빌드 검사: {buildState}";
            status.Text = $"검사 결과: {outcome} | 종료 코드: {(exitCode.HasValue ? exitCode.Value.ToString() : "없음")}";
            lastReport = $"GameTool 운영 통합 검사 결과{Environment.NewLine}" +
                $"시작: {startedAt:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                $"종료: {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}" +
                $"저장소: {repositoryRoot}{Environment.NewLine}" +
                $"Gateway 테스트: {requestedGateway}, 빌드: {requestedBuild}, 구성: {requestedConfiguration}{Environment.NewLine}" +
                $"결과: {outcome}, 종료 코드: {(exitCode.HasValue ? exitCode.Value.ToString() : "없음")}{Environment.NewLine}" +
                staticResult.Text + " | " + gatewayResult.Text + " | " + buildResult.Text + Environment.NewLine +
                new string('-', 60) + Environment.NewLine + log;
            lastJsonReport = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                title = "GameTool 운영 통합 검사",
                startedAt = startedAt.ToString("O"),
                finishedAt = DateTime.Now.ToString("O"),
                repositoryRoot,
                configuration = requestedConfiguration,
                timeoutMinutes,
                timedOut,
                requested = new { gatewayTests = requestedGateway, build = requestedBuild },
                outcome,
                exitCode,
                phases = new
                {
                    staticAudit = new { status = NormalizeState(staticState), detail = staticState },
                    gatewayTests = new { status = NormalizeState(gatewayState), detail = gatewayState },
                    build = new { status = NormalizeState(buildState), detail = buildState }
                },
                log,
                issues = ExtractIssues(log)
            }, new JsonSerializerOptions { WriteIndented = true });
            currentSnapshot = new AuditSnapshot(NormalizeState(staticState), NormalizeState(gatewayState), NormalizeState(buildState), outcome, exitCode, ExtractIssues(log));
            if (previousSnapshot != null)
            {
                comparison.Text = CompareSnapshots(previousSnapshot, currentSnapshot, previousReportPath ?? "이전 검사");
                issueComparison.Text = CompareIssues(previousSnapshot, currentSnapshot);
            }
            if (!IsDisposed) save.Enabled = true;
            try { ArchiveCurrentResult(startedAt); }
            catch (Exception ex) { if (!IsDisposed) status.Text += " | 이력 저장 실패: " + ex.Message; }
            running?.Dispose(); running = null;
            if (closeRequested)
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(Close));
            }
            else if (!IsDisposed)
            {
                execute.Enabled = true; gatewayTests.Enabled = true; runBuild.Enabled = true;
                configuration.Enabled = true; timeoutSelection.Enabled = true; cancel.Enabled = false;
            }
        }
    }
    // ToolExecutionService may return output without line separators. Keep each status entry readable.
    private static string FormatProcessOutput(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"(?<!^)(?=\[(?:INFO|PASS|FAIL|WARN|WARNING|ERROR)\])", "\n");
        normalized = normalized.Replace(".Note:", ".\nNote:");
        return normalized.Replace("\n", Environment.NewLine).TrimEnd('\r', '\n') + Environment.NewLine;
    }

    private static string PhaseState(string log, string pass, string failure, string outcome)
    {
        // A failure marker takes precedence if both success and failure messages exist.
        if (log.Contains(failure, StringComparison.OrdinalIgnoreCase)) return "실패";
        if (log.Contains(pass, StringComparison.Ordinal)) return "통과";
        if (outcome is "취소" or "시간 초과") return "취소/미실행";
        return "미실행/확인 필요";
    }

    // Only lines beginning with [FAIL] are findings. Exclude the GUI's aggregate completion marker.
    // A stable, distinct, ordinal-sorted list makes comparisons independent of log ordering.
    private static string[] ExtractIssues(string log)
    {
        var issues = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string raw in log.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = raw.Trim();
            if (!line.StartsWith("[FAIL]", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Equals("[FAIL] 통합 검사 실패", StringComparison.OrdinalIgnoreCase)) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^\[FAIL\]\s+\d+\s+static audit issue\(s\)\.$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            issues.Add(line);
        }
        return new List<string>(issues).ToArray();
    }

    private static bool HasComparableCoverage(AuditSnapshot previous, AuditSnapshot current)
    {
        static bool Completed(string state) => state is "PASS" or "FAIL";
        static bool Comparable(string before, string after) =>
            (Completed(before) && Completed(after)) || (before == "SKIPPED" && after == "SKIPPED");
        return Comparable(previous.Static, current.Static)
            && Comparable(previous.Gateway, current.Gateway)
            && Comparable(previous.Build, current.Build)
            && previous.Outcome is not ("취소" or "시간 초과" or "실행 오류")
            && current.Outcome is not ("취소" or "시간 초과" or "실행 오류");
    }

    private static string CompareIssues(AuditSnapshot previous, AuditSnapshot current)
    {
        if (!HasComparableCoverage(previous, current))
            return "오류 항목 비교 보류: 이전/현재 검사의 실행 범위가 다르거나 취소·미완료된 검사가 있습니다. 동일한 옵션으로 검사를 완료한 뒤 비교하세요.";
        var oldIssues = new HashSet<string>(previous.Issues, StringComparer.Ordinal);
        var newIssues = new HashSet<string>(current.Issues, StringComparer.Ordinal);
        var added = new List<string>(); var resolved = new List<string>(); var continuing = new List<string>();
        foreach (string issue in newIssues)
            (oldIssues.Contains(issue) ? continuing : added).Add(issue);
        foreach (string issue in oldIssues)
            if (!newIssues.Contains(issue)) resolved.Add(issue);
        added.Sort(StringComparer.Ordinal); resolved.Sort(StringComparer.Ordinal); continuing.Sort(StringComparer.Ordinal);
        var lines = new List<string> { $"오류 비교: 신규 {added.Count}건 / 해결 {resolved.Count}건 / 지속 {continuing.Count}건" };
        foreach (string issue in added) lines.Add("[신규] " + issue);
        foreach (string issue in resolved) lines.Add("[해결] " + issue);
        foreach (string issue in continuing) lines.Add("[지속] " + issue);
        return string.Join(Environment.NewLine, lines);
    }

    private sealed record AuditSnapshot(string Static, string Gateway, string Build, string Outcome, int? ExitCode, string[] Issues);

    private static AuditSnapshot ReadSnapshot(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)
            throw new InvalidDataException("지원하지 않는 검사 결과 형식입니다 (schemaVersion=1 필요).");
        var phases = root.GetProperty("phases");
        static string ReadPhase(JsonElement phases, string name)
        {
            var state = phases.GetProperty(name).GetProperty("status").GetString() ?? "";
            if (state is not ("PASS" or "FAIL" or "SKIPPED" or "CANCELLED" or "UNKNOWN"))
                throw new InvalidDataException("잘못된 검사 상태: " + name);
            return state;
        }
        string outcome = root.GetProperty("outcome").GetString() ?? "";
        int? exitCode = root.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number
            ? code.GetInt32() : null;
        // GT55G/GT55H reports do not contain issues; recover them from their log.
        string[] issues;
        if (root.TryGetProperty("issues", out var issueArray))
        {
            if (issueArray.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("issues 필드는 문자열 배열이어야 합니다.");
            var loaded = new List<string>();
            foreach (var entry in issueArray.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("issues 배열에 문자열이 아닌 항목이 있습니다.");
                string value = entry.GetString() ?? "";
                if (value.StartsWith("[FAIL]", StringComparison.OrdinalIgnoreCase)) loaded.Add(value);
            }
            issues = ExtractIssues(string.Join("\n", loaded));
        }
        else
            issues = root.TryGetProperty("log", out var logElement) && logElement.ValueKind == JsonValueKind.String
                ? ExtractIssues(logElement.GetString() ?? "") : Array.Empty<string>();
        return new AuditSnapshot(ReadPhase(phases, "staticAudit"), ReadPhase(phases, "gatewayTests"),
            ReadPhase(phases, "build"), outcome, exitCode, issues);
    }

    private static string CompareSnapshots(AuditSnapshot previous, AuditSnapshot current, string previousPath)
    {
        var changes = new List<string>();
        static void AddChange(List<string> list, string name, string before, string after)
        {
            if (before == after) return;
            string kind = before is "SKIPPED" or "UNKNOWN" or "CANCELLED"
                || after is "SKIPPED" or "UNKNOWN" or "CANCELLED" ? "검사 범위/완료 여부 변경" :
                before == "PASS" && after == "FAIL" ? "새 오류" :
                before == "FAIL" && after == "PASS" ? "해결" : "상태 변경";
            list.Add($"{name}: {before} → {after} ({kind})");
        }
        AddChange(changes, "정적 검사", previous.Static, current.Static);
        AddChange(changes, "Gateway", previous.Gateway, current.Gateway);
        AddChange(changes, "빌드", previous.Build, current.Build);
        if (changes.Count == 0) return "이전 결과 비교: 검사 단계 상태 변경 없음";
        return "이전 결과 비교: " + string.Join(" | ", changes);
    }

    private void CompareWithPrevious()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "비교할 이전 운영 검사 JSON 선택",
            Filter = "운영 검사 JSON (*.json)|*.json",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var snapshot = ReadSnapshot(dialog.FileName);
            previousSnapshot = snapshot;
            previousReportPath = dialog.FileName;
            comparison.Text = currentSnapshot == null
                ? "이전 결과 불러옴: 새 검사를 실행하면 비교합니다."
                : CompareSnapshots(snapshot, currentSnapshot, dialog.FileName);
            issueComparison.Text = currentSnapshot == null
                ? $"이전 오류 {snapshot.Issues.Length}건 불러옴. 새 검사 후 상세 비교합니다."
                : CompareIssues(snapshot, currentSnapshot);
            if (currentSnapshot != null)
                MessageBox.Show(this, comparison.Text + Environment.NewLine + issueComparison.Text, "운영 검사 결과 비교", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            MessageBox.Show(this, "이전 결과를 불러오지 못했습니다.\n" + ex.Message, "결과 비교", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // History is stored per Windows user, never in the repository or deployed packages.
    private void ArchiveCurrentResult(DateTime startedAt)
    {
        if (lastJsonReport == null) return;
        Directory.CreateDirectory(HistoryDirectory);
        string fileName = $"OperationsAudit-{startedAt:yyyyMMdd-HHmmss-fffffff}-{Guid.NewGuid():N}.json";
        string destination = Path.Combine(HistoryDirectory, fileName);
        string temporary = destination + ".tmp";
        try
        {
            File.WriteAllText(temporary, lastJsonReport, new UTF8Encoding(true));
            File.Move(temporary, destination);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void ShowHistory()
    {
        using var dialog = new Form
        {
            Text = "운영 통합 검사 이력", Width = 900, Height = 520,
            MinimumSize = new Size(680, 360), StartPosition = FormStartPosition.CenterParent
        };
        var list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            MultiSelect = false, HideSelection = false
        };
        list.Columns.Add("검사 시각", 170);
        list.Columns.Add("전체 결과", 100);
        list.Columns.Add("정적 검사", 100);
        list.Columns.Add("Gateway", 100);
        list.Columns.Add("빌드", 100);
        list.Columns.Add("오류 수", 75);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8) };
        var refresh = new Button { Text = "새로 고침", AutoSize = true };
        var choose = new Button { Text = "선택 결과와 비교", AutoSize = true };
        var openFolder = new Button { Text = "이력 폴더 열기", AutoSize = true };
        var searchBox = new TextBox { Width = 220, PlaceholderText = "날짜 / 상태 / 오류 수 검색" };
        toolbar.Controls.AddRange(new Control[] { refresh, choose, openFolder, searchBox });
        var hint = new Label
        {
            Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(8),
            Text = "이력은 사용자 로컬 AppData에 저장됩니다. 비교할 결과를 선택한 후 버튼을 누르세요."
        };
        void Reload()
        {
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                if (!Directory.Exists(HistoryDirectory)) return;
                foreach (var path in Directory.EnumerateFiles(HistoryDirectory, "OperationsAudit-*.json")
                    .OrderByDescending(Path.GetFileName).Take(200))
                {
                    try
                    {
                        var snapshot = ReadSnapshot(path);
                        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                        var root = document.RootElement;
                        string time = root.TryGetProperty("startedAt", out var timeValue)
                            ? timeValue.GetString() ?? "" : "";
                        if (DateTimeOffset.TryParse(time, out var parsed))
                            time = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                        var row = new ListViewItem(time);
                        row.SubItems.Add(snapshot.Outcome);
                        row.SubItems.Add(snapshot.Static);
                        row.SubItems.Add(snapshot.Gateway);
                        row.SubItems.Add(snapshot.Build);
                        row.SubItems.Add(snapshot.Issues.Length.ToString());
                        row.Tag = path;
                        if (string.IsNullOrWhiteSpace(searchBox.Text) ||
                            row.SubItems.Cast<ListViewItem.ListViewSubItem>().Any(cell => cell.Text.Contains(searchBox.Text, StringComparison.OrdinalIgnoreCase)))
                            list.Items.Add(row);
                    }
                    catch (Exception) // A damaged/unsupported history file must not hide valid entries.
                    {
                        var row = new ListViewItem(Path.GetFileName(path));
                        row.SubItems.Add("읽기 실패");
                        row.Tag = path;
                        list.Items.Add(row);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(dialog, "이력을 조회할 수 없습니다.\n" + ex.Message, "검사 이력", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { list.EndUpdate(); }
        }
        void SelectHistory()
        {
            if (list.SelectedItems.Count == 0 || list.SelectedItems[0].Tag is not string path) return;
            try
            {
                var snapshot = ReadSnapshot(path);
                previousSnapshot = snapshot;
                previousReportPath = path;
                comparison.Text = currentSnapshot == null
                    ? "이전 이력 선택됨: 새 검사 후 자동 비교"
                    : CompareSnapshots(snapshot, currentSnapshot, path);
                issueComparison.Text = currentSnapshot == null
                    ? $"이전 오류 {snapshot.Issues.Length}건. 새 검사 후 상세 비교합니다."
                    : CompareIssues(snapshot, currentSnapshot);
                dialog.DialogResult = DialogResult.OK;
                dialog.Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(dialog, "선택한 이력을 읽을 수 없습니다.\n" + ex.Message, "검사 이력", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        searchBox.TextChanged += (_, _) => Reload();
        refresh.Click += (_, _) => Reload();
        choose.Click += (_, _) => SelectHistory();
        list.DoubleClick += (_, _) => SelectHistory();
        openFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(HistoryDirectory);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryDirectory) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "이력 폴더", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        dialog.Controls.Add(list);
        dialog.Controls.Add(hint);
        dialog.Controls.Add(toolbar);
        StudioTheme.Apply(dialog);
        Reload();
        dialog.ShowDialog(this);
    }

    // Analyze archived JSON snapshots only; no scripts, servers, or build processes are launched.
    // A transparent heuristic, not an assertion of operational impact.
    private static string ClassifyIssueSeverity(string issue)
    {
        string value = issue.ToLowerInvariant();
        if (new[] { "data loss", "corrupt", "데이터 손실", "데이터 유실", "손상", "security", "보안", "unauthorized", "인증 우회" }
            .Any(value.Contains)) return "높음";
        if (new[] { "fail", "error", "exception", "missing", "누락", "실패", "오류", "timeout", "시간 초과" }
            .Any(value.Contains)) return "보통";
        return "확인 필요";
    }

    private static int IssuePriority(string issue, int occurrences)
    {
        int baseScore = ClassifyIssueSeverity(issue) switch { "높음" => 70, "보통" => 40, _ => 10 };
        return Math.Min(100, baseScore + Math.Min(30, Math.Max(0, occurrences - 1) * 5));
    }

    // Rule-based suggestions only. Never execute repair commands automatically.
    private static (string Category, string Cause, string Guidance) DiagnoseIssue(string issue)
    {
        string value = issue.ToLowerInvariant();
        if (new[] { "unauthorized", "authentication", "certificate", "인증", "보안", "권한" }.Any(value.Contains))
            return ("인증/보안", "인증 설정, 인증서 또는 실행 계정 권한 불일치 가능성", "인증서 유효기간과 계정 권한을 확인하고, 비밀값을 로그에 노출하지 않은 상태에서 인증 실패 시각의 서버 로그를 대조하세요.");
        if (new[] { "corrupt", "data loss", "데이터 손실", "데이터 유실", "손상", "journal", "database", "redis", "db" }.Any(value.Contains))
            return ("데이터/저장소", "저장소 연결, 데이터 무결성 또는 기록 처리 문제 가능성", "원본 데이터와 로그를 보존한 후 백업 및 무결성을 확인하세요. 복구나 삭제 작업은 원인을 확인하기 전 실행하지 마세요.");
        if (new[] { "timeout", "시간 초과", "connection", "socket", "network", "연결", "포트" }.Any(value.Contains))
            return ("네트워크/시간 초과", "서버 연결 지연, 포트 충돌 또는 응답 지연 가능성", "대상 프로세스 상태, 포트 바인딩, 방화벽 및 요청/응답 시간을 확인하세요.");
        if (new[] { "build", "compile", "msb", "cs0", "nu1", "빌드", "컴파일", "패키지" }.Any(value.Contains))
            return ("빌드/의존성", "프로젝트 참조, 패키지 복원 또는 컴파일 문제 가능성", "실패한 프로젝트와 오류 코드를 확인하고 Release 빌드 및 의존성 복원 결과를 비교하세요.");
        if (new[] { "missing", "not found", "누락", "없음", "경로", "path", "file", "파일" }.Any(value.Contains))
            return ("파일/경로", "필수 파일 누락 또는 상대 경로 불일치 가능성", "파일 존재 여부와 대소문자, 기준 작업 디렉터리 및 스크립트 참조 경로를 확인하세요.");
        if (new[] { "script", "powershell", "python", "스크립트", "실행 정책" }.Any(value.Contains))
            return ("스크립트/실행환경", "스크립트 실행 환경이나 도구 버전 차이 가능성", "실행 경로, PowerShell/Python 버전, 실행 권한과 표준 오류 출력을 확인하세요.");
        return ("기타/미분류", "메시지만으로 원인을 특정하기 어려움", "해당 오류의 직전·직후 로그, 실행 옵션 및 재현 절차를 확인하세요. 자동 분류는 진단 확정이 아닙니다.");
    }

    private void ShowTrends()
    {
        using var dialog = new Form
        {
            Text = "운영 통합 검사 추세 분석", Width = 980, Height = 650,
            MinimumSize = new Size(720, 450), StartPosition = FormStartPosition.CenterParent
        };
        var summary = new Label
        {
            Dock = DockStyle.Top, Height = 82, Padding = new Padding(10),
            Text = "저장된 검사 이력을 분석합니다."
        };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var runsTab = new TabPage("검사별 추세");
        var issuesTab = new TabPage("반복 오류");
        var runs = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        runs.Columns.Add("검사 시각", 180);
        runs.Columns.Add("전체 결과", 100);
        runs.Columns.Add("정적 검사", 110);
        runs.Columns.Add("Gateway", 110);
        runs.Columns.Add("빌드", 110);
        runs.Columns.Add("오류 수", 85);
        runsTab.Controls.Add(runs);
        var issues = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        issues.Columns.Add("우선순위", 90);
        issues.Columns.Add("심각도", 85);
        issues.Columns.Add("유형", 125);
        issues.Columns.Add("발생 횟수", 90);
        issues.Columns.Add("최근 발생", 170);
        issues.Columns.Add("오류 메시지", 560);
        issuesTab.Controls.Add(issues);
        tabs.TabPages.Add(runsTab);
        tabs.TabPages.Add(issuesTab);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        var refresh = new Button { Text = "새로 고침", AutoSize = true };
        var copy = new Button { Text = "분석 요약 복사", AutoSize = true };
        var details = new Button { Text = "선택 오류 상세...", AutoSize = true };
        toolbar.Controls.AddRange(new Control[] { refresh, copy, details });
        string summaryText = "";
        void Reload()
        {
            runs.BeginUpdate(); issues.BeginUpdate();
            try
            {
                runs.Items.Clear(); issues.Items.Clear();
                if (!Directory.Exists(HistoryDirectory))
                {
                    summaryText = "검사 이력이 없습니다. 운영 통합 검사를 먼저 실행하세요.";
                    summary.Text = summaryText;
                    return;
                }
                int success = 0, failed = 0, cancelled = 0, staticFailures = 0, gatewayFailures = 0, buildFailures = 0;
                int invalid = 0;
                var occurrences = new Dictionary<string, (int Count, string Latest)>(StringComparer.Ordinal);
                int total = 0;
                // Bound the scan so that opening the UI remains responsive even with years of history.
                foreach (string path in Directory.EnumerateFiles(HistoryDirectory, "OperationsAudit-*.json")
                    .OrderByDescending(Path.GetFileName).Take(200))
                {
                    try
                    {
                        AuditSnapshot snapshot = ReadSnapshot(path);
                        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                        var root = document.RootElement;
                        string time = root.TryGetProperty("startedAt", out var value) && value.ValueKind == JsonValueKind.String
                            ? value.GetString() ?? "" : "";
                        if (DateTimeOffset.TryParse(time, out var parsed))
                            time = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                        total++;
                        if (snapshot.Outcome == "성공") success++;
                        else if (snapshot.Outcome is "취소" or "시간 초과") cancelled++;
                        else failed++;
                        if (snapshot.Static == "FAIL") staticFailures++;
                        if (snapshot.Gateway == "FAIL") gatewayFailures++;
                        if (snapshot.Build == "FAIL") buildFailures++;
                        var row = new ListViewItem(time);
                        row.SubItems.Add(snapshot.Outcome);
                        row.SubItems.Add(snapshot.Static);
                        row.SubItems.Add(snapshot.Gateway);
                        row.SubItems.Add(snapshot.Build);
                        row.SubItems.Add(snapshot.Issues.Length.ToString());
                        runs.Items.Add(row);
                        foreach (string issue in snapshot.Issues)
                        {
                            if (occurrences.TryGetValue(issue, out var old))
                                occurrences[issue] = (old.Count + 1, old.Latest);
                            else occurrences[issue] = (1, time);
                        }
                    }
                    catch (Exception) { invalid++; }
                }
                foreach (var entry in occurrences.OrderByDescending(x => IssuePriority(x.Key, x.Value.Count))
                    .ThenByDescending(x => x.Value.Count).ThenBy(x => x.Key, StringComparer.Ordinal))
                {
                    string severity = ClassifyIssueSeverity(entry.Key);
                    var row = new ListViewItem(IssuePriority(entry.Key, entry.Value.Count).ToString());
                    row.SubItems.Add(severity);
                    row.SubItems.Add(DiagnoseIssue(entry.Key).Category);
                    row.SubItems.Add(entry.Value.Count.ToString());
                    row.SubItems.Add(entry.Value.Latest);
                    row.SubItems.Add(entry.Key);
                    row.Tag = entry.Key;
                    issues.Items.Add(row);
                }
                double rate = total == 0 ? 0 : 100.0 * success / total;
                summaryText = $"최근 {total}회 검사 | 성공 {success}회 ({rate:F1}%) | 실패/오류 {failed}회 | 취소 {cancelled}회 | 손상된 이력 {invalid}개" + Environment.NewLine +
                    $"단계별 실패: 정적 검사 {staticFailures}회 / Gateway {gatewayFailures}회 / 빌드 {buildFailures}회 | 고유 오류 {occurrences.Count}종 | 반복 오류 {occurrences.Count(x => x.Value.Count > 1)}종 | 높은 심각도 추정 {occurrences.Count(x => ClassifyIssueSeverity(x.Key) == "높음")}종";
                summary.Text = summaryText;
            }
            catch (Exception ex)
            {
                summaryText = "이력 분석 실패: " + ex.Message;
                summary.Text = summaryText;
            }
            finally { runs.EndUpdate(); issues.EndUpdate(); }
        }
        void ShowIssueDetails()
        {
            if (issues.SelectedItems.Count == 0) return;
            var item = issues.SelectedItems[0];
            string issue = item.Tag as string ?? "";
            var diagnosis = DiagnoseIssue(issue);
            string detailsText = $"우선순위 점수: {item.SubItems[0].Text} (자동 추정)\r\n" +
                $"심각도: {item.SubItems[1].Text} (메시지 키워드 기반)\r\n" +
                $"최근 200개 이력 중 발생: {item.SubItems[3].Text}회\r\n" +
                $"최근 발생: {item.SubItems[4].Text}\r\n\r\n" + issue +
                "\r\n\r\n오류 유형: " + diagnosis.Category +
                "\r\n가능한 원인: " + diagnosis.Cause +
                "\r\n확인 및 해결 가이드: " + diagnosis.Guidance +
                "\r\n\r\n주의: 오류 유형, 심각도와 원인은 로그 문구에 기반한 추정이며 실제 장애 영향도는 별도 확인이 필요합니다.";
            using var detailDialog = new Form { Text = "검사 오류 상세", Width = 760, Height = 400,
                MinimumSize = new Size(520, 300), StartPosition = FormStartPosition.CenterParent };
            var detailText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, WordWrap = true, Text = detailsText };
            var copyDetail = new Button { Text = "상세 내용 복사", AutoSize = true };
            copyDetail.Click += (_, _) => { try { Clipboard.SetText(detailsText); }
                catch (Exception ex) { MessageBox.Show(detailDialog, ex.Message, "복사 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning); } };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(8) };
            bottom.Controls.Add(copyDetail);
            detailDialog.Controls.Add(detailText);
            detailDialog.Controls.Add(bottom);
            StudioTheme.Apply(detailDialog);
            detailDialog.ShowDialog(dialog);
        }
        details.Click += (_, _) => ShowIssueDetails();
        issues.DoubleClick += (_, _) => ShowIssueDetails();
        refresh.Click += (_, _) => Reload();
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(summaryText); }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "복사 실패", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        dialog.Controls.Add(tabs);
        dialog.Controls.Add(summary);
        dialog.Controls.Add(toolbar);
        StudioTheme.Apply(dialog);
        Reload();
        dialog.ShowDialog(this);
    }

    private static string CsvCell(string? value)
        => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";

    private static string BuildCsvReport(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var phases = root.GetProperty("phases");
        string Field(string name) => root.TryGetProperty(name, out var value) ? value.ToString() : string.Empty;
        var rows = new List<string> { "구분,항목,값" };
        foreach (string name in new[] { "startedAt", "finishedAt", "repositoryRoot", "configuration", "outcome", "exitCode" })
            rows.Add(string.Join(",", CsvCell("검사"), CsvCell(name), CsvCell(Field(name))));
        foreach (string name in new[] { "staticAudit", "gatewayTests", "build" })
        {
            var phase = phases.GetProperty(name);
            rows.Add(string.Join(",", CsvCell("단계"), CsvCell(name), CsvCell(phase.GetProperty("status").GetString())));
        }
        if (root.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
            foreach (var issue in issues.EnumerateArray())
                if (issue.ValueKind == JsonValueKind.String)
                    rows.Add(string.Join(",", CsvCell("오류"), CsvCell("message"), CsvCell(issue.GetString())));
        return string.Join("\r\n", rows) + "\r\n";
    }

    private static string BuildHtmlReport(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        static string Escape(string? value) => System.Net.WebUtility.HtmlEncode(value ?? string.Empty);
        var builder = new StringBuilder("<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\"><title>GameTool 검사 보고서</title>" +
            "<style>body{font-family:system-ui,sans-serif;max-width:1000px;margin:32px auto;padding:0 16px;line-height:1.6}" +
            "table{border-collapse:collapse;width:100%}th,td{padding:8px;border:1px solid #ccc;text-align:left}" +
            "pre{white-space:pre-wrap;overflow-wrap:anywhere;background:#f5f5f5;padding:16px}</style></head><body><h1>GameTool 운영 통합 검사</h1><table>");
        foreach (string name in new[] { "startedAt", "finishedAt", "repositoryRoot", "configuration", "outcome", "exitCode" })
        {
            string value = root.TryGetProperty(name, out var field) ? field.ToString() : "";
            builder.Append("<tr><th>").Append(Escape(name)).Append("</th><td>").Append(Escape(value)).Append("</td></tr>");
        }
        builder.Append("</table><h2>검사 단계</h2><table><tr><th>단계</th><th>상태</th></tr>");
        var phases = root.GetProperty("phases");
        foreach (string name in new[] { "staticAudit", "gatewayTests", "build" })
            builder.Append("<tr><td>").Append(Escape(name)).Append("</td><td>")
                .Append(Escape(phases.GetProperty(name).GetProperty("status").GetString())).Append("</td></tr>");
        builder.Append("</table><h2>오류 항목</h2><ul>");
        if (root.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
            foreach (var issue in issues.EnumerateArray())
                if (issue.ValueKind == JsonValueKind.String)
                    builder.Append("<li>").Append(Escape(issue.GetString())).Append("</li>");
        builder.Append("</ul><h2>전체 로그</h2><pre>");
        if (root.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.String)
            builder.Append(Escape(log.GetString()));
        return builder.Append("</pre></body></html>").ToString();
    }

    private void SaveReport()
    {
        if (lastReport == null || lastJsonReport == null) return;
        using var dialog = new SaveFileDialog
        {
            Title = "운영 통합 검사 결과 저장",
            Filter = "텍스트 파일 (*.txt)|*.txt|JSON 파일 (*.json)|*.json|CSV 파일 (*.csv)|*.csv|HTML 보고서 (*.html)|*.html",
            FileName = "GameTool-OperationsAudit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string extension = dialog.FilterIndex switch { 2 => ".json", 3 => ".csv", 4 => ".html", _ => ".txt" };
            string target = Path.ChangeExtension(dialog.FileName, extension);
            string content = dialog.FilterIndex switch
            {
                2 => lastJsonReport,
                3 => BuildCsvReport(lastJsonReport),
                4 => BuildHtmlReport(lastJsonReport),
                _ => lastReport
            };
            File.WriteAllText(target, content, new UTF8Encoding(true));
            MessageBox.Show(this, "검사 결과를 저장했습니다.", "저장 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "결과 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

}
