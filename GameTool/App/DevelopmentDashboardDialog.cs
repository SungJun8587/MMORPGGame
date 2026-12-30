using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only development dashboard and cancellable sequential workspace validation.</summary>
internal sealed class DevelopmentDashboardDialog : Form
{
    private readonly string repositoryRoot;
    private readonly string? gameDataRoot;
    private readonly ListView checks = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
    private readonly Label summary = new() { Dock = DockStyle.Top, Height = 48, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Bottom, Height = 18 };
    private readonly Button run = new() { Text = "전체 검증 시작", Width = 140 };
    private readonly Button cancel = new() { Text = "중단", Width = 90, Enabled = false };
    private readonly Button copy = new() { Text = "결과 복사", Width = 110 };
    private readonly Button refreshHistory = new() { Text = "검사 이력 새로고침", AutoSize = true };
    private readonly Button openTrend = new() { Text = "오류 추세 / 상세", AutoSize = true };
    private readonly Button openAudit = new() { Text = "월드 데이터 검사", AutoSize = true };
    private readonly Button openFrame = new() { Text = "프레임 분석", AutoSize = true };
    private readonly Label workspaceSummary = new() { Dock = DockStyle.Top, Height = 94, Padding = new Padding(10, 4, 10, 4), AutoEllipsis = true };
    private readonly Label diagnosticsSummary = new() { Dock = DockStyle.Top, Height = 76, Padding = new Padding(10, 5, 10, 5), AutoEllipsis = true };
    private readonly Button refreshDiagnostics = new() { Text = "빌드 / 성능 새로고침", AutoSize = true };
    private readonly Button diagnosticHistory = new() { Text = "진단 이력 / 비교", AutoSize = true };
    private readonly Label historySummary = new() { Dock = DockStyle.Top, Height = 52, Padding = new Padding(10, 5, 10, 5), AutoEllipsis = true };
    private CancellationTokenSource? cancellation;
    private readonly List<(string Name, Func<CancellationToken, CheckResult> Validate)> steps;

    private sealed record CheckResult(bool Passed, string Details);

    internal DevelopmentDashboardDialog(string repositoryRoot, string? gameDataRoot)
    {
        this.repositoryRoot = repositoryRoot;
        this.gameDataRoot = gameDataRoot;
        Text = "통합 개발 대시보드 / 원클릭 검증";
        Width = 1180; Height = 790; MinimumSize = new Size(820, 610);
        StartPosition = FormStartPosition.CenterParent;
        steps = new()
        {
            ("프로젝트 구조", CheckProjects),
            ("GameTool 스크립트", CheckScripts),
            ("GameData 및 맵 JSON", CheckMaps),
            ("맵 임시 파일", CheckMapTemporaryFiles),
            ("리소스 폴더", CheckAssets),
            ("빌드 결과물", CheckBuildOutputs)
        };
        checks.Columns.Add("상태", 105);
        checks.Columns.Add("검사 단계", 230);
        checks.Columns.Add("상세", 670);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 84, Padding = new Padding(8, 6, 8, 4), WrapContents = true, AutoScroll = true };
        buttons.Controls.AddRange(new Control[] { run, cancel, copy, refreshHistory, refreshDiagnostics, diagnosticHistory, openTrend, openAudit, openFrame });
        var shortcuts = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 76, Padding = new Padding(8, 4, 8, 4), WrapContents = true, AutoScroll = true };
        void OpenTool(string label, Func<Form> factory)
        {
            var button = new Button { Text = label, AutoSize = true, Height = 32 };
            button.Click += (_, _) =>
            {
                if (cancellation != null) { MessageBox.Show(this, "검증 완료 후 실행하세요."); return; }
                try { using var dialog = factory(); dialog.ShowDialog(this); UpdateWorkspaceSummary(); UpdateAuditHistory(); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, label); }
            };
            shortcuts.Controls.Add(button);
        }
        OpenTool("통합 설정", () => new UnifiedSettingsDialog(repositoryRoot));
        OpenTool("통합 빌드", () => new ProjectBuildDialog(repositoryRoot));
        OpenTool("통합 테스트", () => new IntegratedTestDialog(repositoryRoot));
        OpenTool("프로젝트 상태", () => new ProjectHealthDialog(repositoryRoot, gameDataRoot));
        OpenTool("GameData 통합 검사", () => new GameDataSafetyDialog(gameDataRoot is { Length: > 0 } && Directory.Exists(gameDataRoot) ? gameDataRoot : throw new DirectoryNotFoundException("GameData를 먼저 선택하세요.")));
        OpenTool("로컬 서버", () => new ServerManagerDialog(gameDataRoot ?? "", repositoryRoot));
        OpenTool("리소스 통합 검사", () => new ResourceIntegrityDialog(repositoryRoot, gameDataRoot));
        OpenTool("MySQL · Redis", () => new DatabaseDiagnosticsDialog(repositoryRoot));
        OpenTool("Redis Heartbeat", () => new RedisHeartbeatMonitorDialog(repositoryRoot));
        OpenTool("배포 버전 이력", () => new ReleaseVersionsDialog(repositoryRoot));
        OpenTool("통합 성능 모니터", () => new UnifiedPerformanceDialog(repositoryRoot));
        OpenTool("통합 오류 분석", () => new IntegratedIncidentDialog(repositoryRoot));
        OpenTool("실행 로그", () => new ExecutionLogDashboardDialog());
        refreshDiagnostics.Click += (_, _) => { UpdateWorkspaceSummary(); UpdateDiagnostics(); SaveDiagnosticSnapshot(); };
        diagnosticHistory.Click += (_, _) => ShowDiagnosticHistory();
        refreshHistory.Click += (_, _) => UpdateAuditHistory();
        openTrend.Click += (_, _) => ShowAuditTrend();
        openAudit.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(this.gameDataRoot) || !Directory.Exists(this.gameDataRoot))
            { MessageBox.Show(this, "유효한 GameData 경로를 먼저 선택하세요."); return; }
            using var dialog = new WorldAuditDialog(this.gameDataRoot);
            dialog.ShowDialog(this);
            UpdateAuditHistory();
        };
        openFrame.Click += (_, _) => { using var dialog = new ClientFrameAnalysisDialog(); dialog.ShowDialog(this); };
        run.Click += async (_, _) => await RunChecksAsync();
        cancel.Click += (_, _) => cancellation?.Cancel();
        copy.Click += (_, _) =>
        {
            var lines = checks.Items.Cast<ListViewItem>()
                .Select(x => string.Join("\t", x.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(c => c.Text)));
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
        };
        Controls.Add(checks);
        Controls.Add(progress);
        Controls.Add(summary);
        Controls.Add(historySummary);
        Controls.Add(diagnosticsSummary);
        Controls.Add(buttons);
        Controls.Add(workspaceSummary);
        Controls.Add(shortcuts);
        summary.Text = "  검증 대기 | 읽기 전용 검사만 실행하며 빌드·배포·파일 삭제는 수행하지 않습니다.";
        foreach (var step in steps) AddRow("대기", step.Name, "검증 시작을 누르세요.");
        Shown += (_, _) => { UpdateAuditHistory(); UpdateDiagnostics(); UpdateWorkspaceSummary(); };
        FormClosing += (_, e) =>
        {
            if (cancellation != null) { cancellation.Cancel(); e.Cancel = true; }
        };
    }

    private void UpdateWorkspaceSummary()
    {
        string build = DevelopmentWorkspaceService.LatestHistory(repositoryRoot, "UnifiedBuild");
        string test = DevelopmentWorkspaceService.LatestHistory(repositoryRoot, "IntegratedTest");
        string dataState = gameDataRoot != null && Directory.Exists(gameDataRoot) ? "선택됨" : "미선택";
        string dataHistory = gameDataRoot != null && Directory.Exists(gameDataRoot) ? DevelopmentWorkspaceService.LatestHistory(gameDataRoot, "DataIntegrity") : "미검사";
        string testState = Directory.Exists(Path.Combine(repositoryRoot, "GameTest")) ? "폴더 발견" : "폴더 없음";
        workspaceSummary.Text = $"GameData: {dataState} | GameTest: {testState} | 서버 상태는 실제 모니터에서 조회\n최근 통합 빌드: {build}\n최근 통합 테스트: {test}\n최근 GameData 검사: {dataHistory}";
    }

    // Phase 22: read-only build artifact and frame-log snapshot. Never infer build success
    // from a DLL alone; timestamps and existence are only artifact observations.
    private void UpdateDiagnostics()
    {
        var buildLines = new List<string>();
        foreach (var (name, relative) in new[]
        {
            ("GameTool", "GameTool/Bin/Release/GameTool.dll"),
            ("GameViewer", "GameViewer/Bin/Release/GameViewer.dll"),
            ("GatewayServer", "GameServer/GatewayServer/Bin/Release/Game.GatewayServer.dll")
        })
        {
            try
            {
                string path = Path.Combine(repositoryRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path))
                    buildLines.Add($"{name}: 결과물 발견 ({File.GetLastWriteTime(path):MM-dd HH:mm}, {new FileInfo(path).Length / 1024:N0} KiB)");
                else buildLines.Add($"{name}: 지정 경로에 결과물 없음");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { buildLines.Add($"{name}: 확인 실패 ({ex.Message})"); }
        }
        string frame = "GameViewer 프레임 로그 없음";
        try
        {
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
            string? newest = Directory.Exists(logDir) ? Directory.EnumerateFiles(logDir, "frame-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
            if (newest != null)
            {
                string? lastPacing = null;
                // Streaming read: bounded memory even for large logs.
                foreach (string line in File.ReadLines(newest))
                    if (line.Contains("PACING ", StringComparison.Ordinal)) lastPacing = line;
                if (lastPacing == null) frame = $"프레임 로그 발견, PACING 기록 없음 ({Path.GetFileName(newest)})";
                else
                {
                    var parts = new List<string>();
                    foreach (string key in new[] { "fps", "p99Ms", "over33", "skipped" })
                    {
                        var value = ReadMetric(lastPacing, key);
                        if (value.HasValue)
                            parts.Add(key + "=" + value.Value.ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    frame = $"최근 PACING: {string.Join(" / ", parts)} ({Path.GetFileName(newest)}, {File.GetLastWriteTime(newest):MM-dd HH:mm})";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { frame = "프레임 로그 읽기 실패: " + ex.Message; }
        diagnosticsSummary.Text = "빌드 결과물 (성공 여부 미확인): " + string.Join(" | ", buildLines) +
            Environment.NewLine + frame;
    }

    // Phase 23: observations only. Build execution status cannot be inferred from DLL files.
    private sealed record DiagnosticSnapshot(DateTime CapturedUtc, string BuildAndFrameSummary,
        Dictionary<string, BuildArtifact>? Artifacts = null, FrameMetrics? Frame = null);
    private sealed record BuildArtifact(bool Exists, long? Bytes, DateTime? ModifiedUtc);
    private sealed record FrameMetrics(double? Fps, double? P99Ms, double? Over33, double? Skipped,
        string? LogFile, DateTime? ModifiedUtc);

    private static double? ReadMetric(string line, string key) => GameViewerFrameLogParser.ReadMetric(line, key);

    // A DLL is an artifact observation, not proof of a successful build.
    private DiagnosticSnapshot CaptureDiagnosticSnapshot()
    {
        var artifacts = new Dictionary<string, BuildArtifact>(StringComparer.Ordinal);
        foreach (var (name, relative) in new[]
        {
            ("GameTool", "GameTool/Bin/Release/GameTool.dll"),
            ("GameViewer", "GameViewer/Bin/Release/GameViewer.dll"),
            ("GatewayServer", "GameServer/GatewayServer/Bin/Release/Game.GatewayServer.dll")
        })
        {
            try
            {
                var path = Path.Combine(repositoryRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                var info = new FileInfo(path);
                artifacts[name] = info.Exists
                    ? new BuildArtifact(true, info.Length, info.LastWriteTimeUtc)
                    : new BuildArtifact(false, null, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { artifacts[name] = new BuildArtifact(false, null, null); }
        }
        FrameMetrics? frame = null;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
            var latest = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "frame-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
            if (latest != null)
            {
                string? pacing = null;
                foreach (var line in File.ReadLines(latest))
                    if (line.Contains("PACING ", StringComparison.Ordinal)) pacing = line;
                frame = new FrameMetrics(pacing == null ? null : ReadMetric(pacing, "fps"),
                    pacing == null ? null : ReadMetric(pacing, "p99Ms"),
                    pacing == null ? null : ReadMetric(pacing, "over33"),
                    pacing == null ? null : ReadMetric(pacing, "skipped"),
                    Path.GetFileName(latest), File.GetLastWriteTimeUtc(latest));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { /* Preserve artifact observations if frame logs cannot be read. */ }
        return new DiagnosticSnapshot(DateTime.UtcNow, diagnosticsSummary.Text, artifacts, frame);
    }

    private static string CompareDiagnosticSnapshots(DiagnosticSnapshot current, DiagnosticSnapshot? previous)
    {
        if (previous == null) return "이전 기록 없음";
        var lines = new List<string>();
        foreach (var name in new[] { "GameTool", "GameViewer", "GatewayServer" })
        {
            if (current.Artifacts is not { } currentArtifacts ||
                previous.Artifacts is not { } previousArtifacts ||
                !currentArtifacts.TryGetValue(name, out var now) || now is null ||
                !previousArtifacts.TryGetValue(name, out var before) || before is null) continue;
            string state = now.Exists == before.Exists ? "존재 상태 동일" :
                (now.Exists ? "결과물 발견" : "결과물 없음");
            if (now.Exists && before.Exists && now.ModifiedUtc != before.ModifiedUtc)
                state += " / 수정 시각 변경";
            lines.Add(name + ": " + state + " (빌드 성공 판정 아님)");
        }
        static string Delta(string name, double? a, double? b, string unit)
            => a.HasValue && b.HasValue ? $"{name}: {a.Value - b.Value:+0.##;-0.##;0} {unit} (현재 {a.Value:0.##}, 이전 {b.Value:0.##})"
                : name + ": 비교 가능한 수치 없음";
        lines.Add(Delta("FPS", current.Frame?.Fps, previous.Frame?.Fps, "fps"));
        lines.Add(Delta("p99", current.Frame?.P99Ms, previous.Frame?.P99Ms, "ms"));
        lines.Add(Delta("33ms 초과", current.Frame?.Over33, previous.Frame?.Over33, "건"));
        lines.Add(Delta("스킵", current.Frame?.Skipped, previous.Frame?.Skipped, "건"));
        if (current.Frame?.LogFile == previous.Frame?.LogFile &&
            current.Frame?.ModifiedUtc == previous.Frame?.ModifiedUtc && current.Frame != null)
            lines.Add("주의: 동일한 로그 파일의 동일 시점 기록이므로 독립적인 성능 측정이 아닙니다.");
        return string.Join(Environment.NewLine, lines);
    }

    private string DiagnosticHistoryFolder() => GameToolHistoryPaths.ForProject("DiagnosticHistory", repositoryRoot);

    private void SaveDiagnosticSnapshot()
    {
        try
        {
            string folder = DiagnosticHistoryFolder();
            Directory.CreateDirectory(folder);
            var snapshot = CaptureDiagnosticSnapshot();
            string file = Path.Combine(folder, "Diagnostic-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture) + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(false));
            // Limit retained observations; do not touch audit reports or GameData.
            foreach (string old in Directory.EnumerateFiles(folder, "Diagnostic-*.json")
                .OrderByDescending(Path.GetFileName).Skip(100))
                try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, "진단 이력 저장 실패: " + ex.Message, "GameTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowDiagnosticHistory()
    {
        string folder;
        try { folder = DiagnosticHistoryFolder(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { MessageBox.Show(this, ex.Message); return; }
        if (!Directory.Exists(folder))
        { MessageBox.Show(this, "진단 이력이 없습니다. '빌드 / 성능 새로고침'을 눌러 기록하세요."); return; }
        var history = new List<DiagnosticSnapshot>();
        int skipped = 0;
        foreach (string file in Directory.EnumerateFiles(folder, "Diagnostic-*.json")
            .OrderByDescending(Path.GetFileName).Take(100))
        {
            try
            {
                var item = JsonSerializer.Deserialize<DiagnosticSnapshot>(File.ReadAllText(file));
                if (item != null) history.Add(item); else skipped++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { skipped++; }
        }
        if (history.Count == 0) { MessageBox.Show(this, "읽을 수 있는 진단 이력이 없습니다."); return; }
        using var dialog = new Form { Text = "빌드 결과물 / 프레임 진단 이력 (최근 100회)",
            Width = 980, Height = 590, MinimumSize = new Size(650, 400), StartPosition = FormStartPosition.CenterParent };
        var list = new ListBox { Dock = DockStyle.Left, Width = 220 };
        var detail = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Both, WordWrap = false };
        var compare = new Label { Dock = DockStyle.Top, Height = 45,
            Text = $"기록 {history.Count}건 / 읽기 실패 {skipped}건 · 빌드 성공 여부가 아닌 파일 및 로그 관측 이력입니다." };
        foreach (var item in history) list.Items.Add(item.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        list.SelectedIndexChanged += (_, _) =>
        {
            int i = list.SelectedIndex;
            if (i < 0) return;
            string current = history[i].BuildAndFrameSummary;
            string prior = i + 1 < history.Count ? history[i + 1].BuildAndFrameSummary : "(이전 기록 없음)";
            compare.Text = "구조화된 관측 지표 비교 (실제 빌드 실행 결과는 포함되지 않음)";
            detail.Text = "[지표 변화]" + Environment.NewLine +
                CompareDiagnosticSnapshots(history[i], i + 1 < history.Count ? history[i + 1] : null) +
                Environment.NewLine + Environment.NewLine + "[선택한 관측]" + Environment.NewLine + current +
                Environment.NewLine + Environment.NewLine + "[직전 관측]" + Environment.NewLine + prior;
        };
        dialog.Controls.Add(detail);
        dialog.Controls.Add(list);
        dialog.Controls.Add(compare);
        list.SelectedIndex = 0;
        dialog.ShowDialog(this);
    }

    // Phase 20: display the latest world-audit history without modifying GameData.
    // The directory and schema match WorldAuditDialog (Phase 19).
    private void UpdateAuditHistory()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDataRoot) || !Directory.Exists(gameDataRoot))
            { historySummary.Text = "월드 검사 이력: GameData 경로를 확인하세요."; return; }
            string folder = GameToolHistoryPaths.ForProject("WorldAuditHistory", gameDataRoot);
            if (!Directory.Exists(folder))
            { historySummary.Text = "월드 검사 이력 없음 — '월드 데이터 검사'에서 첫 검사를 실행하세요."; return; }
            var files = Directory.EnumerateFiles(folder, "WorldAudit-*.json")
                .OrderByDescending(Path.GetFileName).Take(2).ToArray();
            if (files.Length == 0)
            { historySummary.Text = "월드 검사 이력 없음 — '월드 데이터 검사'에서 첫 검사를 실행하세요."; return; }
            var current = WorldAuditHistoryReader.Read(files[0]);
            string trend = "비교할 이전 검사 없음";
            if (files.Length > 1)
            {
                var previous = WorldAuditHistoryReader.Read(files[1]);
                trend = $"신규 {current.Keys.Except(previous.Keys).Count()} / 해결 {previous.Keys.Except(current.Keys).Count()} / 유지 {current.Keys.Intersect(previous.Keys).Count()}";
            }
            historySummary.Text = $"최근 월드 검사: 오류 {current.Errors} / 경고 {current.Warnings} | {trend} | {Path.GetFileNameWithoutExtension(files[0])}";
        }
        catch (Exception ex)
        {
            historySummary.Text = "월드 검사 이력을 읽지 못했습니다: " + ex.Message;
        }
    }

    // Phase 21: browse the last 30 persisted world-audit scans, without modifying GameData.
    private string? AuditHistoryFolder()
    {
        if (string.IsNullOrWhiteSpace(gameDataRoot) || !Directory.Exists(gameDataRoot)) return null;
        return GameToolHistoryPaths.ForProject("WorldAuditHistory", gameDataRoot);
    }

    private void ShowAuditTrend()
    {
        var folder = AuditHistoryFolder();
        if (folder == null || !Directory.Exists(folder))
        {
            MessageBox.Show(this, "월드 검사 이력이 없습니다. 먼저 월드 데이터 검사를 실행하세요.");
            return;
        }
        var snapshots = new List<WorldAuditHistoryReader.Snapshot>();
        int unreadable = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "WorldAudit-*.json")
            .OrderByDescending(Path.GetFileName).Take(30))
        {
            try { snapshots.Add(WorldAuditHistoryReader.Read(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            { unreadable++; }
        }
        if (snapshots.Count == 0) { MessageBox.Show(this, "읽을 수 있는 검사 이력이 없습니다."); return; }
        using var dialog = new Form { Text = "월드 검사 추세 및 오류 상세 (최근 30회)",
            Width = 1050, Height = 650, MinimumSize = new Size(720, 450), StartPosition = FormStartPosition.CenterParent };
        var scans = new ListView { Dock = DockStyle.Top, Height = 235, View = View.Details,
            FullRowSelect = true, GridLines = true, MultiSelect = false };
        scans.Columns.Add("검사 시각 (로컬)", 190);
        scans.Columns.Add("오류", 75);
        scans.Columns.Add("경고", 75);
        scans.Columns.Add("오류 변화", 120);
        scans.Columns.Add("오류 추세 (상대)", 320);
        int maxErrors = Math.Max(1, snapshots.Max(x => x.Errors));
        for (int i = 0; i < snapshots.Count; i++)
        {
            var current = snapshots[i];
            string delta = i + 1 < snapshots.Count ? (current.Errors - snapshots[i + 1].Errors).ToString("+0;-0;0") : "—";
            int blocks = current.Errors == 0 ? 0 : Math.Max(1, (int)Math.Round(20d * current.Errors / maxErrors));
            var row = new ListViewItem(current.CheckedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            row.SubItems.Add(current.Errors.ToString());
            row.SubItems.Add(current.Warnings.ToString());
            row.SubItems.Add(delta);
            row.SubItems.Add(new string('█', blocks));
            row.Tag = current;
            scans.Items.Add(row);
        }
        var details = new ListView { Dock = DockStyle.Fill, View = View.Details,
            FullRowSelect = true, GridLines = true };
        details.Columns.Add("수준", 85);
        details.Columns.Add("파일", 280);
        details.Columns.Add("내용", 610);
        var info = new Label { Dock = DockStyle.Top, Height = 36, AutoEllipsis = true,
            Text = $"최근 {snapshots.Count}회 · 읽기 실패 {unreadable}건 · 행 선택 시 해당 검사 상세 표시" };
        scans.SelectedIndexChanged += (_, _) =>
        {
            details.BeginUpdate();
            try
            {
                details.Items.Clear();
                if (scans.SelectedItems.Count == 0) return;
                var snapshot = (WorldAuditHistoryReader.Snapshot)scans.SelectedItems[0].Tag!;
                foreach (var issue in snapshot.Issues)
                {
                    var row = new ListViewItem(issue.Level);
                    row.SubItems.Add(issue.File);
                    row.SubItems.Add(issue.Message);
                    details.Items.Add(row);
                }
                info.Text = $"{Path.GetFileName(snapshot.File)} · 오류 {snapshot.Errors} / 경고 {snapshot.Warnings} / 전체 {snapshot.Issues.Count}";
            }
            finally { details.EndUpdate(); }
        };
        dialog.Controls.Add(details);
        dialog.Controls.Add(info);
        dialog.Controls.Add(scans);
        scans.Items[0].Selected = true;
        dialog.ShowDialog(this);
    }

    private void AddRow(string state, string name, string details)
    {
        var row = new ListViewItem(state);
        row.SubItems.Add(name);
        row.SubItems.Add(details);
        row.ForeColor = state == "정상" ? Color.DarkGreen : state == "확인 필요" || state == "오류" ? Color.DarkOrange : SystemColors.WindowText;
        checks.Items.Add(row);
    }

    private async Task RunChecksAsync()
    {
        if (cancellation != null) return;
        using var source = new CancellationTokenSource();
        cancellation = source;
        run.Enabled = false;
        cancel.Enabled = true;
        checks.Items.Clear();
        progress.Maximum = steps.Count;
        progress.Value = 0;
        int passed = 0, issues = 0;
        try
        {
            foreach (var step in steps)
            {
                if (source.IsCancellationRequested) break;
                AddRow("검사 중", step.Name, "확인 중...");
                int index = checks.Items.Count - 1;
                CheckResult result;
                try { result = await Task.Run(() => step.Validate(source.Token), source.Token); }
                catch (OperationCanceledException) { checks.Items[index].Text = "중단"; break; }
                catch (Exception ex) { result = new CheckResult(false, "검사 오류: " + ex.Message); }
                checks.Items[index].Text = result.Passed ? "정상" : "확인 필요";
                checks.Items[index].SubItems[2].Text = result.Details;
                checks.Items[index].ForeColor = result.Passed ? Color.DarkGreen : Color.DarkOrange;
                if (result.Passed) passed++; else issues++;
                progress.Value = checks.Items.Count;
                summary.Text = $"  정상 {passed}개 | 확인 필요 {issues}개 | 진행 {checks.Items.Count}/{steps.Count}";
            }
            summary.Text = $"  정상 {passed}개 | 확인 필요 {issues}개 | " +
                (source.IsCancellationRequested ? "사용자가 검증을 중단했습니다." : "검증 완료 (읽기 전용)");
        }
        finally
        {
            cancellation = null;
            cancel.Enabled = false;
            run.Enabled = true;
        }
    }

    private CheckResult CheckProjects(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var paths = new[] { "GameTool/GameTool.csproj", "GameViewer", "GameServer", "Library", "XlsxConverter", "GameTest" };
        var missing = paths.Where(p => !File.Exists(Path.Combine(repositoryRoot, p)) && !Directory.Exists(Path.Combine(repositoryRoot, p))).ToArray();
        return new(missing.Length == 0, missing.Length == 0 ? "프로젝트 폴더 및 GameTool.csproj 확인" : "누락: " + string.Join(", ", missing));
    }

    private CheckResult CheckScripts(CancellationToken token)
    {
        string root = Path.Combine(repositoryRoot, "GameTool", "Scripts");
        if (!Directory.Exists(root)) return new(false, "Scripts 폴더 없음");
        var missing = new[] { "Client", "Server", "Tool" }.Where(n => !Directory.Exists(Path.Combine(root, n))).ToArray();
        int count = 0;
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            if (path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) count++;
        }
        return new(missing.Length == 0 && count > 0, $"스크립트 {count}개; " + (missing.Length == 0 ? "분류 폴더 확인" : "누락: " + string.Join(", ", missing)));
    }

    private CheckResult CheckMaps(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(gameDataRoot)) return new(false, "GameData 경로가 적용되지 않았습니다.");
        string dir = Path.Combine(gameDataRoot, "Maps");
        if (!Directory.Exists(dir)) return new(false, "Maps 폴더 없음: " + dir);
        int valid = 0;
        var invalid = new List<string>();
        foreach (string path in Directory.EnumerateFiles(dir, "*.map.json", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            if (path.EndsWith(".tmp.map.json", StringComparison.OrdinalIgnoreCase)) continue;
            try { using var stream = File.OpenRead(path); using var json = JsonDocument.Parse(stream); valid++; }
            catch (Exception ex) { invalid.Add(Path.GetFileName(path) + ": " + ex.Message); }
        }
        return new(valid > 0 && invalid.Count == 0, $"유효 JSON {valid}개, 오류 {invalid.Count}개" +
            (invalid.Count > 0 ? " | " + string.Join("; ", invalid.Take(3)) : ""));
    }

    private CheckResult CheckMapTemporaryFiles(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(gameDataRoot)) return new(false, "GameData 경로가 적용되지 않았습니다.");
        string dir = Path.Combine(gameDataRoot, "Maps");
        if (!Directory.Exists(dir)) return new(false, "Maps 폴더 없음");
        var files = Directory.EnumerateFiles(dir, "*.tmp.map.json", SearchOption.TopDirectoryOnly).ToArray();
        token.ThrowIfCancellationRequested();
        return new(files.Length == 0, files.Length == 0 ? "임시 맵 파일 없음" : $"임시 맵 파일 {files.Length}개 (자동 삭제하지 않음)");
    }

    private CheckResult CheckAssets(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(gameDataRoot)) return new(false, "GameData 경로가 적용되지 않았습니다.");
        if (!Directory.Exists(gameDataRoot)) return new(false, "GameData 폴더 없음");
        var dirs = Directory.EnumerateDirectories(gameDataRoot).Select(Path.GetFileName).OrderBy(x => x).ToArray();
        return new(dirs.Length > 0, "GameData 하위 폴더: " + string.Join(", ", dirs.Take(12)));
    }

    private CheckResult CheckBuildOutputs(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string tool = Path.Combine(repositoryRoot, "GameTool", "Bin", "Release", "GameTool.dll");
        bool exists = File.Exists(tool);
        return new(exists, exists ? "GameTool Release DLL 발견 (최신 빌드 여부는 미검증)" : "GameTool Release DLL 없음 (빌드 실행 안 함)");
    }
}
