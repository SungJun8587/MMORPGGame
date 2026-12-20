using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Analyzes compiler diagnostics from GT19 logs without changing source files.</summary>
internal sealed class ExecutionErrorAnalysisDialog : Form
{
    private static readonly Regex Diagnostic = new(
        @"(?<file>[^\r\n]*?\.(?:cs|csproj|props|targets))\s*(?:\((?<line>\d+)(?:,\d+)?\))?\s*:\s*(?<severity>error|warning)\s+(?<code>[A-Za-z]{1,6}\d{3,6})\s*:\s*(?<message>[^\r\n]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private static readonly Regex ProjectSuffix = new(
        @"\[(?<project>[^\[\]\r\n]+\.(?:csproj|vbproj|fsproj))\]\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MMORPGGame", "GameTool", "ExecutionLogs");
    private readonly ComboBox severity = new() { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox projectSelection = new() { Width = 190, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox logSelection = new() { Width = 240, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button changesView = new() { Text = "신규·해결 오류", AutoSize = true };
    private readonly Button priorityView = new() { Text = "반복 오류 우선순위", AutoSize = true };
    private readonly Button trendView = new() { Text = "오류 추세 그래프", AutoSize = true };
    private readonly Button regressionExport = new() { Text = "오류 증감 CSV", AutoSize = true };
    private readonly ComboBox grouping = new() { Width = 115, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button htmlExport = new() { Text = "HTML 보고서", AutoSize = true };
    private readonly CheckBox deduplicate = new() { Text = "로그 내 중복 제거", Checked = true, AutoSize = true };
    private readonly Button trendExport = new() { Text = "로그별 추세 CSV", AutoSize = true };
    private readonly Button copyLocation = new() { Text = "파일:줄 복사", AutoSize = true };
    private readonly Button openSource = new() { Text = "소스 위치 열기", AutoSize = true };
    private readonly Label comparison = new() { Dock = DockStyle.Bottom, Height = 28 };
    private readonly TextBox search = new() { Width = 230, PlaceholderText = "오류 코드/파일/메시지" };
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, MultiSelect = false,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 28 };
    private readonly List<DiagnosticEntry> entries = new();
    private readonly Dictionary<string, string> logSignatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> logTimes = new(StringComparer.OrdinalIgnoreCase);
    private sealed record DiagnosticEntry(string Severity, string Code, string File, string Line, string Message, string Log, string Project);

    public ExecutionErrorAnalysisDialog()
    {
        Text = "빌드 오류·경고 분석";
        Width = 1200; Height = 690; MinimumSize = new Size(800, 450);
        StartPosition = FormStartPosition.CenterParent;
        // GT30: the many GT22-GT29 commands need a wrapping, scrollable toolbar.
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, Height = 116, Padding = new Padding(6),
            WrapContents = true, AutoScroll = true
        };
        var refresh = new Button { Text = "로그 분석", AutoSize = true };
        var export = new Button { Text = "검색 결과 CSV 저장", AutoSize = true };
        severity.Items.AddRange(new object[] { "전체", "오류", "경고" });
        severity.SelectedIndex = 0;
        grouping.Items.AddRange(new object[] { "상세", "코드별 집계", "파일별 집계", "프로젝트별 집계" });
        grouping.SelectedIndex = 0;
        bar.Controls.Add(search); bar.Controls.Add(severity); bar.Controls.Add(grouping);
        bar.Controls.Add(logSelection); bar.Controls.Add(projectSelection);
        bar.Controls.Add(refresh); bar.Controls.Add(export); bar.Controls.Add(htmlExport);
        bar.Controls.Add(deduplicate); bar.Controls.Add(openSource); bar.Controls.Add(copyLocation); bar.Controls.Add(trendExport);
        bar.Controls.Add(regressionExport); bar.Controls.Add(changesView); bar.Controls.Add(priorityView); bar.Controls.Add(trendView);
        grid.Columns.Add("Severity", "구분");
        grid.Columns.Add("Code", "코드");
        grid.Columns.Add("File", "파일");
        grid.Columns.Add("Line", "줄");
        grid.Columns.Add("Message", "메시지");
        grid.Columns.Add("Log", "로그 파일");
        grid.Columns["Message"]!.FillWeight = 200;
        Controls.Add(grid); Controls.Add(comparison); Controls.Add(status); Controls.Add(bar);
        refresh.Click += async (_, _) => await AnalyzeAsync();
        search.TextChanged += (_, _) => Filter();
        severity.SelectedIndexChanged += (_, _) => Filter();
        grouping.SelectedIndexChanged += (_, _) => Filter();
        logSelection.SelectedIndexChanged += (_, _) => Filter();
        projectSelection.SelectedIndexChanged += (_, _) => Filter();
        regressionExport.Click += (_, _) => ExportRegressions();
        changesView.Click += (_, _) => ShowChanges();
        priorityView.Click += (_, _) => ShowPriorities();
        trendView.Click += (_, _) => ShowTrend();
        openSource.Click += (_, _) => OpenSelectedSource();
        copyLocation.Click += (_, _) => CopySelectedLocation();
        trendExport.Click += (_, _) => ExportTrend();
        export.Click += (_, _) => Export();
        htmlExport.Click += (_, _) => ExportHtml();
        deduplicate.CheckedChanged += (_, _) => Filter();
        Shown += async (_, _) => await AnalyzeAsync();
    }

    private static IEnumerable<DiagnosticEntry> Parse(string text, string logName)
    {
        foreach (var line in text.Split('\n'))
        {
            Match match;
            try { match = Diagnostic.Match(line.TrimEnd('\r')); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!match.Success) continue;
            var message = match.Groups["message"].Value.Trim();
            var project = "";
            try
            {
                var suffix = ProjectSuffix.Match(message);
                if (suffix.Success)
                {
                    project = Path.GetFileNameWithoutExtension(suffix.Groups["project"].Value.Replace('\\', '/'));
                    message = message[..suffix.Index].TrimEnd();
                }
            }
            catch (RegexMatchTimeoutException) { }
            yield return new DiagnosticEntry(
                match.Groups["severity"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) ? "오류" : "경고",
                match.Groups["code"].Value.ToUpperInvariant(),
                match.Groups["file"].Value.Trim(),
                match.Groups["line"].Value,
                message,
                logName, project);
        }
    }

    // Session-local cache: a changed log is reparsed; unchanged logs reuse parsed diagnostics.
    // Bounded to the newest 1,000 log files and cleared if a file disappears.
    private sealed record CachedLog(long Size, DateTime ModifiedUtc, List<DiagnosticEntry> Diagnostics, string Signature);
    private static readonly Dictionary<string, CachedLog> logCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object cacheLock = new();
    private sealed record AnalysisResult(List<DiagnosticEntry> Entries, Dictionary<string, DateTime> Times, Dictionary<string, string> Signatures);

    private static AnalysisResult ReadLogs()
    {
        var result = new List<DiagnosticEntry>();
        var times = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var signatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(LogDirectory)) return new AnalysisResult(result, times, signatures);
        var files = Directory.EnumerateFiles(LogDirectory, "*.log", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc).Take(1000).ToArray();
        lock (cacheLock)
        {
            var activePaths = new HashSet<string>(files.Select(info => info.FullName), StringComparer.OrdinalIgnoreCase);
            foreach (var old in logCache.Keys.Where(key => !activePaths.Contains(key)).ToArray())
                logCache.Remove(old);
        }
        foreach (var file in files)
        {
            try
            {
                var name = file.Name;
                var modified = file.LastWriteTimeUtc;
                var size = file.Length;
                CachedLog? cached;
                lock (cacheLock) logCache.TryGetValue(file.FullName, out cached);
                if (cached == null || cached.Size != size || cached.ModifiedUtc != modified)
                {
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    // Bound memory use; skip the partial first line when seeking into a log.
                    bool truncated = stream.Length > 2 * 1024 * 1024;
                    if (truncated) stream.Seek(-2 * 1024 * 1024, SeekOrigin.End);
                    using var reader = new StreamReader(stream, Encoding.UTF8, true);
                    if (truncated) reader.ReadLine();
                    var content = reader.ReadToEnd();
                    // GT29 metadata is at the START of the log. A large log may be
                    // tail-truncated for diagnostics, so read its header separately.
                    stream.Seek(0, SeekOrigin.Begin);
                    using var headerReader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true);
                    string? meta = null;
                    for (int headerLine = 0; headerLine < 12; headerLine++)
                    {
                        var line = headerReader.ReadLine();
                        if (line == null) break;
                        if (line.Contains("[META] ", StringComparison.Ordinal)) { meta = line; break; }
                    }
                    var signature = meta == null ? "" : meta[(meta.IndexOf("[META] ", StringComparison.Ordinal) + 7)..].Trim();
                    cached = new CachedLog(size, modified, Parse(content, name).ToList(), signature);
                    lock (cacheLock) logCache[file.FullName] = cached;
                }
                times[name] = modified;
                signatures[name] = cached.Signature;
                result.AddRange(cached.Diagnostics);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new AnalysisResult(result, times, signatures);
    }

    private async Task AnalyzeAsync()
    {
        status.Text = "로그 분석 중...";
        try
        {
            var found = await Task.Run(ReadLogs);
            if (IsDisposed) return;
            entries.Clear(); entries.AddRange(found.Entries);
            logTimes.Clear();
            foreach (var pair in found.Times) logTimes[pair.Key] = pair.Value;
            logSignatures.Clear();
            foreach (var pair in found.Signatures) logSignatures[pair.Key] = pair.Value;
            logSelection.BeginUpdate();
            try
            {
                var previous = logSelection.SelectedItem?.ToString();
                logSelection.Items.Clear();
                logSelection.Items.Add("전체 로그");
                foreach (var pair in logTimes.OrderByDescending(p => p.Value))
                    logSelection.Items.Add(pair.Key);
                logSelection.SelectedItem = previous != null && logSelection.Items.Contains(previous)
                    ? previous : "전체 로그";
            }
            finally { logSelection.EndUpdate(); }
            projectSelection.BeginUpdate();
            try
            {
                var previousProject = projectSelection.SelectedItem?.ToString();
                projectSelection.Items.Clear();
                projectSelection.Items.Add("전체 프로젝트");
                foreach (var project in entries.Select(e => e.Project.Length == 0 ? "(프로젝트 미확인)" : e.Project)
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    projectSelection.Items.Add(project);
                projectSelection.SelectedItem = previousProject != null && projectSelection.Items.Contains(previousProject)
                    ? previousProject : "전체 프로젝트";
            }
            finally { projectSelection.EndUpdate(); }
            Filter();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status.Text = "로그 분석 실패: " + ex.Message;
        }
    }

    private void Filter()
    {
        var query = search.Text.Trim();
        var kind = severity.SelectedItem?.ToString() ?? "전체";
        var selectedLog = logSelection.SelectedItem?.ToString() ?? "전체 로그";
        var selectedProject = projectSelection.SelectedItem?.ToString() ?? "전체 프로젝트";
        var filtered = entries.Where(e =>
            (selectedLog == "전체 로그" || e.Log.Equals(selectedLog, StringComparison.OrdinalIgnoreCase)) &&
            (selectedProject == "전체 프로젝트" || (e.Project.Length == 0 ? "(프로젝트 미확인)" : e.Project)
                .Equals(selectedProject, StringComparison.OrdinalIgnoreCase)) &&
            (kind == "전체" || e.Severity == kind) &&
            (query.Length == 0 || e.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.File.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        if (deduplicate.Checked)
            filtered = filtered.DistinctBy(e => (e.Log, e.Severity, e.Code,
                e.File.ToUpperInvariant(), e.Line, e.Message)).ToList();
        grid.Rows.Clear();
        var mode = grouping.SelectedItem?.ToString() ?? "상세";
        if (mode == "상세")
        {
            foreach (var e in filtered)
            {
                int row = grid.Rows.Add(e.Severity, e.Code, e.File, e.Line, e.Message, e.Log);
                grid.Rows[row].Tag = e;
            }
        }
        else
        {
            // Keep the existing columns for CSV compatibility; place count in the Line column.
            var groups = filtered.GroupBy(e => mode == "코드별 집계" ? e.Code :
                mode == "파일별 집계" ? e.File :
                    (e.Project.Length > 0 ? e.Project : "(프로젝트 미확인)"))
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                var first = g.First();
                grid.Rows.Add("집계", mode == "코드별 집계" ? g.Key : "",
                    mode == "코드별 집계" ? "" : g.Key,
                    g.Count().ToString(CultureInfo.InvariantCulture), "발생 횟수", "");
            }
        }
        openSource.Enabled = mode == "상세";
        copyLocation.Enabled = mode == "상세";
        int errors = entries.Count(e => e.Severity == "오류");
        int warnings = entries.Count - errors;
        var common = entries.GroupBy(e => e.Code).OrderByDescending(g => g.Count()).FirstOrDefault();
        status.Text = $"표시 {grid.Rows.Count} / 분석 {entries.Count}건 | 오류 {errors} | 경고 {warnings}"
            + (common == null ? "" : $" | 최다 코드 {common.Key} ({common.Count()}회)");
        UpdateComparison();
    }

    private void UpdateComparison()
    {
        // Compare only the newest two log files that contain diagnostics; these are not necessarily builds.
        var recent = LatestDiagnosticLogs();
        if (recent.Length < 2)
        {
            comparison.Text = "비교: 동일 스크립트/구성의 GT29 로그 2개가 필요합니다.";
            return;
        }
        var now = entries.Where(e => e.Log.Equals(recent[0], StringComparison.OrdinalIgnoreCase)).ToList();
        var before = entries.Where(e => e.Log.Equals(recent[1], StringComparison.OrdinalIgnoreCase)).ToList();
        int errorDelta = now.Count(e => e.Severity == "오류") - before.Count(e => e.Severity == "오류");
        int warningDelta = now.Count(e => e.Severity == "경고") - before.Count(e => e.Severity == "경고");
        comparison.Text = $"동일 실행 조건 로그 비교: {recent[0]} vs {recent[1]} | 오류 {errorDelta:+#;-#;0} | 경고 {warningDelta:+#;-#;0} (로그별 발생 건수)";
    }

    private void OpenSelectedSource()
    {
        if (grid.CurrentRow?.Tag is not DiagnosticEntry entry) return;
        string path = entry.File.Trim().Trim('"');
        // Never execute an arbitrary path from log content; only reveal an existing absolute source file.
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
        {
            MessageBox.Show(this, "소스 파일이 없거나 상대 경로입니다. 파일을 직접 확인하세요.");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true,
                ArgumentList = { "/select,", path }
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, "파일 위치 열기 실패: " + ex.Message);
        }
    }


    private void CopySelectedLocation()
    {
        if (grid.CurrentRow?.Tag is not DiagnosticEntry entry) return;
        var location = entry.File + (entry.Line.Length == 0 ? "" : ":" + entry.Line);
        try { Clipboard.SetText(location); }
        catch (System.Runtime.InteropServices.ExternalException ex)
        { MessageBox.Show(this, "클립보드 복사 실패: " + ex.Message); }
    }


    // Compare diagnostic identities across the latest two logs that contain compiler diagnostics.
    // This is a log comparison, not an assertion that both logs represent the same build configuration.
    private void ExportRegressions()
    {
        var recent = LatestDiagnosticLogs();
        if (recent.Length < 2)
        {
            MessageBox.Show(this, "비교할 진단 로그가 2개 이상 필요합니다.");
            return;
        }
        using var dialog = new SaveFileDialog
        { Filter = "CSV 파일|*.csv", FileName = "GameTool_DiagnosticDelta.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            // Group by severity + code + source location; compare counts rather than text formatting.
            string Key(DiagnosticEntry e) => string.Join("|", e.Severity, e.Code,
                e.File.Replace('/', '\\').ToUpperInvariant(), e.Line);
            IEnumerable<DiagnosticEntry> ForLog(string name)
            {
                var rows = entries.Where(e => e.Log.Equals(name, StringComparison.OrdinalIgnoreCase));
                return deduplicate.Checked ? rows.DistinctBy(e => (e.Log, e.Severity, e.Code,
                    e.File.ToUpperInvariant(), e.Line, e.Message)) : rows;
            }
            var before = ForLog(recent[1]).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
            var after = ForLog(recent[0]).GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("Severity,Code,File,Line,PreviousCount,CurrentCount,Delta,PreviousLog,CurrentLog");
            foreach (var key in before.Keys.Union(after.Keys).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var parts = key.Split('|', 4);
                var oldCount = before.GetValueOrDefault(key);
                var newCount = after.GetValueOrDefault(key);
                writer.WriteLine(string.Join(",", Csv(parts[0]), Csv(parts[1]), Csv(parts[2]),
                    Csv(parts[3]), oldCount, newCount, newCount - oldCount,
                    Csv(recent[1]), Csv(recent[0])));
            }
            MessageBox.Show(this, "진단 증감 CSV 저장 완료. 서로 다른 빌드 설정일 수 있으니 확인하세요.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "증감 CSV 저장 실패: " + ex.Message);
        }
    }


    // Each diagnostic is an identity, not an occurrence count. Keep message in the
    // identity to distinguish separate diagnostics reported on the same line.
    private static string Identity(DiagnosticEntry e) =>
        string.Join("\u001f", e.Severity, e.Code, e.File.Replace('/', '\\').Trim().ToUpperInvariant(),
            e.Line, e.Message.Trim());

    private IEnumerable<DiagnosticEntry> RowsFor(string name)
    {
        var rows = entries.Where(e => e.Log.Equals(name, StringComparison.OrdinalIgnoreCase));
        return deduplicate.Checked ? rows.DistinctBy(Identity) : rows;
    }

    private string[] ComparableLogs()
    {
        // Compare only runs with an identical explicit script/config/role signature.
        // Legacy GT19~GT28 logs without metadata are excluded rather than guessed.
        var candidates = logTimes.OrderByDescending(p => p.Value).Select(p => p.Key)
            .Where(name => entries.Any(e => e.Log.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .Where(name => logSignatures.TryGetValue(name, out var signature) && signature.Length > 0)
            .ToArray();
        foreach (var latest in candidates)
        {
            var signature = logSignatures[latest];
            var previous = candidates.SkipWhile(name => name != latest).Skip(1)
                .FirstOrDefault(name => logSignatures[name] == signature);
            if (previous != null) return new[] { latest, previous };
        }
        return Array.Empty<string>();
    }

    private string[] LatestDiagnosticLogs() => ComparableLogs();

    private static void ShowTable(Form owner, string title, string[] headings, IEnumerable<string[]> rows)
    {
        using var dialog = new Form
        {
            Text = title, Width = 1050, Height = 610, MinimumSize = new Size(650, 400),
            StartPosition = FormStartPosition.CenterParent
        };
        var table = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        foreach (var heading in headings) table.Columns.Add(heading, heading);
        foreach (var row in rows) table.Rows.Add(row.Cast<object>().ToArray());
        dialog.Controls.Add(table);
        dialog.ShowDialog(owner);
    }

    private void ShowChanges()
    {
        var logs = LatestDiagnosticLogs();
        if (logs.Length < 2)
        {
            MessageBox.Show(this, "진단 메시지가 포함된 로그 2개가 필요합니다.");
            return;
        }
        var current = RowsFor(logs[0]).GroupBy(Identity).ToDictionary(g => g.Key, g => g.First());
        var previous = RowsFor(logs[1]).GroupBy(Identity).ToDictionary(g => g.Key, g => g.First());
        var changed = current.Where(p => !previous.ContainsKey(p.Key))
            .Select(p => (Kind: "신규", Entry: p.Value))
            .Concat(previous.Where(p => !current.ContainsKey(p.Key))
                .Select(p => (Kind: "해결", Entry: p.Value)))
            .OrderBy(p => p.Kind).ThenBy(p => p.Entry.Code)
            .Select(p => new[] { p.Kind, p.Entry.Severity, p.Entry.Code,
                p.Entry.Project, p.Entry.File, p.Entry.Line, p.Entry.Message }).ToList();
        ShowTable(this, $"GT27 | 신규·해결 진단 ({logs[1]} → {logs[0]})",
            new[] { "변화", "구분", "코드", "프로젝트", "파일", "줄", "메시지" }, changed);
    }

    private void ShowPriorities()
    {
        // A repeated diagnostic is ranked by the number of distinct log files
        // where it occurred, rather than duplicate lines in one build log.
        var ranked = entries.GroupBy(Identity)
            .Select(g => new
            {
                Entry = g.First(),
                LogCount = g.Select(e => e.Log).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Occurrences = g.Count()
            })
            .OrderByDescending(x => x.LogCount)
            .ThenBy(x => x.Entry.Severity == "오류" ? 0 : 1)
            .ThenByDescending(x => x.Occurrences)
            .Take(500)
            .Select(x => new[] { x.LogCount.ToString(CultureInfo.InvariantCulture),
                x.Occurrences.ToString(CultureInfo.InvariantCulture), x.Entry.Severity,
                x.Entry.Code, x.Entry.Project, x.Entry.File, x.Entry.Line, x.Entry.Message });
        ShowTable(this, "GT27 | 반복 진단 우선순위 (서로 다른 로그 기준)",
            new[] { "발생 로그 수", "출력 횟수", "구분", "코드", "프로젝트", "파일", "줄", "메시지" }, ranked);
    }

    private void ShowTrend()
    {
        var samples = logTimes.OrderBy(p => p.Value).TakeLast(30)
            .Select(p =>
            {
                var rows = RowsFor(p.Key).ToArray();
                return (Label: p.Value.ToLocalTime().ToString("MM-dd HH:mm"),
                    Errors: rows.Count(e => e.Severity == "오류"),
                    Warnings: rows.Count(e => e.Severity == "경고"));
            }).ToArray();
        if (samples.Length == 0)
        {
            MessageBox.Show(this, "분석할 로그가 없습니다.");
            return;
        }
        using var dialog = new Form
        {
            Text = "최근 로그 오류·경고 추세 (최대 30개)",
            Width = 960, Height = 520, StartPosition = FormStartPosition.CenterParent
        };
        var chart = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        chart.Paint += (_, e) =>
        {
            var g = e.Graphics;
            var area = new Rectangle(64, 25, Math.Max(1, chart.ClientSize.Width - 90),
                Math.Max(1, chart.ClientSize.Height - 105));
            int maximum = Math.Max(1, samples.Max(x => Math.Max(x.Errors, x.Warnings)));
            using var axisPen = new Pen(Color.DimGray, 1);
            using var errorPen = new Pen(Color.Firebrick, 2);
            using var warningPen = new Pen(Color.DarkOrange, 2);
            g.DrawLine(axisPen, area.Left, area.Top, area.Left, area.Bottom);
            g.DrawLine(axisPen, area.Left, area.Bottom, area.Right, area.Bottom);
            for (int tick = 0; tick <= 4; tick++)
            {
                int y = area.Bottom - (int)Math.Round(area.Height * tick / 4d);
                g.DrawString((maximum * tick / 4d).ToString("0.#"), Font, Brushes.Black, 8, y - 8);
            }
            System.Drawing.Point PointAt(int i, int value) => new(
                area.Left + (int)Math.Round(area.Width * i / (double)Math.Max(1, samples.Length - 1)),
                area.Bottom - (int)Math.Round(area.Height * value / (double)maximum));
            for (int i = 1; i < samples.Length; i++)
            {
                g.DrawLine(errorPen, PointAt(i - 1, samples[i - 1].Errors), PointAt(i, samples[i].Errors));
                g.DrawLine(warningPen, PointAt(i - 1, samples[i - 1].Warnings), PointAt(i, samples[i].Warnings));
            }
            for (int i = 0; i < samples.Length; i++)
            {
                var error = PointAt(i, samples[i].Errors);
                var warning = PointAt(i, samples[i].Warnings);
                g.FillEllipse(Brushes.Firebrick, error.X - 3, error.Y - 3, 6, 6);
                g.FillEllipse(Brushes.DarkOrange, warning.X - 3, warning.Y - 3, 6, 6);
            }
            g.DrawString("빨강: 오류    주황: 경고", Font, Brushes.Black, area.Left, area.Bottom + 12);
            g.DrawString(samples[0].Label, Font, Brushes.Black, area.Left, area.Bottom + 36);
            if (samples.Length > 1)
            {
                var last = samples[^1].Label;
                var size = g.MeasureString(last, Font);
                g.DrawString(last, Font, Brushes.Black, area.Right - size.Width, area.Bottom + 36);
            }
        };
        chart.Resize += (_, _) => chart.Invalidate();
        dialog.Controls.Add(chart);
        dialog.ShowDialog(this);
    }

    private void ExportTrend()
    {
        using var dialog = new SaveFileDialog
        { Filter = "CSV 파일|*.csv", FileName = "GameTool_LogTrend.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("Log,ModifiedUtc,Errors,Warnings,Total");
            foreach (var pair in logTimes.OrderBy(p => p.Value))
            {
                var diagnostics = entries.Where(e => e.Log.Equals(pair.Key, StringComparison.OrdinalIgnoreCase));
                if (deduplicate.Checked)
                    diagnostics = diagnostics.DistinctBy(e => (e.Log, e.Severity, e.Code,
                        e.File.ToUpperInvariant(), e.Line, e.Message));
                var snapshot = diagnostics.ToArray();
                var errors = snapshot.Count(e => e.Severity == "오류");
                writer.WriteLine(string.Join(",", Csv(pair.Key), Csv(pair.Value.ToString("O")),
                    errors.ToString(CultureInfo.InvariantCulture),
                    (snapshot.Length - errors).ToString(CultureInfo.InvariantCulture),
                    snapshot.Length.ToString(CultureInfo.InvariantCulture)));
            }
            MessageBox.Show(this, "로그별 진단 추세 CSV 저장 완료 (로그는 빌드 단위와 다를 수 있음)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(this, "CSV 저장 실패: " + ex.Message); }
    }

    private static string Html(string value) => System.Net.WebUtility.HtmlEncode(value);

    private void ExportHtml()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "HTML 보고서|*.html", FileName = "GameTool_Diagnostics.html"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var html = new StringBuilder();
            html.Append("<!doctype html><html lang=\"ko\"><head><meta charset=\"utf-8\">")
                .Append("<title>GameTool 진단 보고서</title>")
                .Append("<style>body{font:14px system-ui;margin:24px}table{border-collapse:collapse;width:100%}")
                .Append("th,td{border:1px solid #ccc;padding:7px;text-align:left;word-break:break-all}")
                .Append("th{background:#eee}tr:nth-child(even){background:#fafafa}</style></head><body>")
                .Append("<h1>GameTool 빌드 진단 보고서</h1><p>")
                .Append(Html(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz")))
                .Append(" · 표시 행 ").Append(grid.Rows.Count).Append("</p><table><thead><tr>");
            foreach (DataGridViewColumn column in grid.Columns)
                html.Append("<th>").Append(Html(column.HeaderText)).Append("</th>");
            html.Append("</tr></thead><tbody>");
            foreach (DataGridViewRow row in grid.Rows)
            {
                html.Append("<tr>");
                foreach (DataGridViewCell cell in row.Cells)
                    html.Append("<td>").Append(Html(cell.Value?.ToString() ?? "")).Append("</td>");
                html.Append("</tr>");
            }
            html.Append("</tbody></table></body></html>");
            File.WriteAllText(dialog.FileName, html.ToString(), new UTF8Encoding(false));
            MessageBox.Show(this, "HTML 보고서 저장 완료");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "HTML 보고서 저장 실패: " + ex.Message);
        }
    }

    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    private void Export()
    {
        using var dialog = new SaveFileDialog { Filter = "CSV 파일|*.csv", FileName = "GameTool_Diagnostics.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("Severity,Code,File,Line,Message,Log");
            foreach (DataGridViewRow row in grid.Rows)
            {
                writer.WriteLine(string.Join(",", Enumerable.Range(0, 6)
                    .Select(i => Csv(row.Cells[i].Value?.ToString() ?? ""))));
            }
            MessageBox.Show(this, "CSV 저장 완료");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "CSV 저장 실패: " + ex.Message);
        }
    }
}
