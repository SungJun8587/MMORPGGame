using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Offline analysis of GameViewer frame logs. No script execution or file modification.</summary>
internal sealed class ClientFrameAnalysisDialog : Form
{
    private readonly TextBox path = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly DataGridView metrics = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect };
    private readonly TextBox report = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 28 };
    private readonly List<FrameRow> rows = new();
    private static readonly Regex KindRegex = new(@"\b(PACING|NETWORK|GPU)\s", RegexOptions.Compiled);
    private static readonly Regex MetricRegex = new(@"([A-Za-z][A-Za-z0-9_]*)=([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);
    private static readonly string[] Pacing = { "fps", "low1", "p95Ms", "p99Ms", "maxMs", "tickAvgMs", "paintUpdateAvgMs", "queueAvgMs", "over20", "over33", "over50", "over250", "skipped", "uiAllocKiBPerSec", "gc0", "gc1", "gc2" };
    private static readonly string[] Network = { "packets", "avgMs", "maxMs", "budgetHits", "peakQueue", "peakBytes", "remainingQueue", "remainingBytes", "connectionPeakQueue", "connectionPeakBytes" };
    private static readonly string[] Gpu = { "samples", "modelBytes", "evictions", "trimMs", "readCalls", "readBytes", "readMs" };

    private sealed record FrameRow(string Kind, Dictionary<string, double> Values);

    internal ClientFrameAnalysisDialog()
    {
        Text = "GameViewer | 프레임 로그 분석";
        Width = 1080; Height = 750; MinimumSize = new Size(760, 500);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        var open = new Button { Text = "로그 열기", AutoSize = true };
        var latest = new Button { Text = "최신 로그", AutoSize = true };
        var export = new Button { Text = "CSV 내보내기", AutoSize = true };
        open.Click += (_, _) => OpenLog();
        latest.Click += (_, _) => OpenLatest();
        export.Click += (_, _) => ExportCsv();
        actions.Controls.AddRange(new Control[] { open, latest, export });
        layout.Controls.Add(actions, 0, 0);
        layout.Controls.Add(path, 0, 1);
        metrics.Columns.Add("kind", "구분");
        metrics.Columns.Add("metric", "지표");
        metrics.Columns.Add("count", "윈도 수");
        metrics.Columns.Add("mean", "평균");
        metrics.Columns.Add("min", "최소");
        metrics.Columns.Add("max", "최대");
        metrics.Columns.Add("sum", "합계");
        layout.Controls.Add(metrics, 0, 2);
        layout.Controls.Add(report, 0, 3);
        Controls.Add(layout);
        Controls.Add(status);
        StudioTheme.Apply(this);
        OpenLatest(silent: true);
    }

    private void OpenLog()
    {
        using var picker = new OpenFileDialog { Filter = "GameViewer 프레임 로그 (frame-*.log)|frame-*.log|로그 파일 (*.log)|*.log|모든 파일 (*.*)|*.*", CheckFileExists = true };
        if (picker.ShowDialog(this) == DialogResult.OK) LoadLog(picker.FileName);
    }

    private void OpenLatest(bool silent = false)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameViewer", "Logs");
        var latest = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "frame-*.log").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        if (latest != null) LoadLog(latest);
        else if (!silent) MessageBox.Show(this, "프레임 로그를 찾지 못했습니다. 로그 열기로 직접 선택하세요.");
        else status.Text = "프레임 로그를 선택하세요.";
    }

    private void LoadLog(string file)
    {
        try
        {
            var parsed = new List<FrameRow>();
            foreach (var line in File.ReadLines(file))
            {
                var kind = KindRegex.Match(line);
                if (!kind.Success) continue;
                var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (Match metric in MetricRegex.Matches(line))
                    if (double.TryParse(metric.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                        values[metric.Groups[1].Value] = value;
                parsed.Add(new FrameRow(kind.Groups[1].Value, values));
            }
            rows.Clear(); rows.AddRange(parsed);
            path.Text = file;
            Populate();
            status.Text = $"로그 {rows.Count:N0}개 윈도 분석 완료 (원본 변경 없음)";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "로그 읽기 오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private void Populate()
    {
        metrics.Rows.Clear();
        var sb = new StringBuilder();
        sb.AppendLine("GameViewer 프레임 로그 분석");
        sb.AppendLine("참고: 평균은 기록된 집계 윈도의 평균이며 전체 프레임의 실제 백분위수가 아닙니다.");
        foreach (var group in new[] { ("PACING", Pacing), ("NETWORK", Network), ("GPU", Gpu) })
        {
            var selected = rows.Where(r => r.Kind == group.Item1).ToArray();
            sb.AppendLine($"{group.Item1}: {selected.Length:N0}개 윈도");
            foreach (var key in group.Item2)
            {
                var values = selected.Where(r => r.Values.ContainsKey(key)).Select(r => r.Values[key]).ToArray();
                if (values.Length == 0) continue;
                var avg = values.Average(); var min = values.Min(); var max = values.Max(); var sum = values.Sum();
                metrics.Rows.Add(group.Item1, key, values.Length, F(avg), F(min), F(max), F(sum));
                if (group.Item1 == "PACING" && (key == "p99Ms" || key == "maxMs" || key == "over33" || key == "skipped"))
                    sb.AppendLine($"  {key}: 평균 {F(avg)}, 최대 {F(max)}");
            }
        }
        sb.AppendLine();
        sb.AppendLine("진단 참고: p99Ms/maxMs는 느린 프레임의 정도, over33/skipped는 지연 발생 빈도를 나타냅니다.");
        sb.AppendLine("NETWORK/GPU 수치만으로 병목 원인을 확정할 수 없으며 해당 시점의 원본 로그와 함께 비교해야 합니다.");
        report.Text = sb.ToString();
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private void ExportCsv()
    {
        if (metrics.Rows.Count == 0) { MessageBox.Show(this, "먼저 로그를 분석하세요."); return; }
        using var picker = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "GameViewer-FrameSummary.csv" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var writer = new StreamWriter(picker.FileName, false, new UTF8Encoding(true));
            writer.WriteLine("Kind,Metric,Windows,Mean,Min,Max,Sum");
            foreach (DataGridViewRow row in metrics.Rows)
                writer.WriteLine(string.Join(",", row.Cells.Cast<DataGridViewCell>().Select(c => c.Value?.ToString() ?? "")));
            status.Text = "CSV 저장 완료: " + picker.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "CSV 저장 오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
