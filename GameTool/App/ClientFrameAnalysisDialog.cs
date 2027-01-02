using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Threading.Tasks;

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
    private readonly FrameSessionAnalysis analysis = new();
    private System.Threading.CancellationTokenSource? active;
    private bool closing;
    private readonly Timer refreshTimer = new() { Interval = 1500 };
    private readonly CheckBox live = new() { Text = "실시간 갱신 (1.5초)", AutoSize = true };
    private readonly Label diagnosis = new() { Dock = DockStyle.Top, Height = 55, AutoEllipsis = true, Padding = new Padding(8) };
    private string? currentFile;
    private bool loading;

    private readonly string? repositoryRoot;
    internal ClientFrameAnalysisDialog(string? root = null)
    {
        repositoryRoot = root ?? UnifiedLogPaths.Repository();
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
        var cancel = new Button { Text = "분석 취소", AutoSize = true };
        cancel.Click += (_, _) => { live.Checked = false; active?.Cancel(); };
        var more = new Button { Text = "선택 세션 갱신", AutoSize = true };
        more.Click += (_, _) => { if (currentFile != null) LoadLog(currentFile); };
        actions.Controls.AddRange(new Control[] { open, latest, more, export, live, cancel });
        live.CheckedChanged += (_, _) =>
        {
            refreshTimer.Enabled = live.Checked;
            if (live.Checked) RefreshLive();
        };
        refreshTimer.Tick += (_, _) => RefreshLive();
        FormClosing += (_, _) => { closing = true; active?.Cancel(); refreshTimer.Stop(); };
        FormClosed += (_, _) => refreshTimer.Dispose();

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
        Controls.Add(diagnosis);
        Controls.Add(status);
        StudioTheme.Apply(this);
        Shown += (_, _) => OpenLatest(silent: true);
    }

    private void OpenLog()
    {
        using var picker = new OpenFileDialog { Filter = "GameViewer 프레임 로그 (frame-*.log)|frame-*.log|로그 파일 (*.log)|*.log|모든 파일 (*.*)|*.*", CheckFileExists = true };
        if (picker.ShowDialog(this) == DialogResult.OK) LoadLog(picker.FileName);
    }

    private void OpenLatest(bool silent = false) => _ = LoadAsync(null, true, silent);
    private void RefreshLive()
    {
        if (!loading && live.Checked) _ = LoadAsync(currentFile, true, true);
    }
    private void LoadLog(string file, bool quiet = false) => _ = LoadAsync(file, false, quiet);
    private async Task LoadAsync(string? file, bool followLatest, bool quiet)
    {
        if (loading || closing) return;
        loading = true;
        using var cts = new System.Threading.CancellationTokenSource(); active = cts;
        status.Text = "세션 분석 중...";
        try
        {
            string? selected = await Task.Run(() => followLatest ? UnifiedLogPaths.LatestFrame(repositoryRoot) ?? file : file, cts.Token);
            if (closing || IsDisposed) return;
            if (selected == null) { status.Text = "프레임 로그를 선택하세요."; return; }
            bool continuous = !live.Checked;
            do
            {
                var result = await Task.Run(() => analysis.Read(selected, cts.Token), cts.Token);
                if (closing || IsDisposed) return;
                currentFile = result.File; path.Text = result.File;
                Populate(result);
                status.Text = $"분할 {result.Segments}개 · {result.Windows:N0}개 윈도 · 접근 실패 {result.Failures} · 긴 줄 제외 {result.Oversized}" +
                    (result.Backlog ? " · 읽기 계속 (취소 가능)" : "");
                if (!result.Backlog || !continuous) break;
                cts.Token.ThrowIfCancellationRequested();
            } while (true);
        }
        catch (OperationCanceledException) { if (!closing) status.Text = "분석 취소"; }
        catch (Exception ex)
        {
            if (!closing) { status.Text = ex.Message; if (!quiet) MessageBox.Show(this, ex.Message, "로그 읽기 오류"); }
        }
        finally { active = null; loading = false; }
    }

    private void Populate(FrameSessionAnalysis.Snapshot snapshot)
    {
        metrics.Rows.Clear();
        var sb = new StringBuilder();
        sb.AppendLine("GameViewer 프레임 로그 분석");
        sb.AppendLine("평균은 기록된 집계 윈도의 평균이며 전체 프레임의 실제 백분위수가 아닙니다.");
        foreach (var group in FrameSessionAnalysis.Groups)
        {
            sb.AppendLine($"{group.Kind}: {snapshot.Counts.GetValueOrDefault(group.Kind):N0}개 윈도");
            foreach (var key in group.Keys)
            {
                var m = snapshot.Metrics.FirstOrDefault(x => x.Kind == group.Kind && x.Key == key);
                if (m == null) continue;
                double avg = m.Sum / m.Count;
                metrics.Rows.Add(group.Kind, key, m.Count, F(avg), F(m.Min), F(m.Max), F(m.Sum));
                if (group.Kind == "PACING" && (key == "p99Ms" || key == "maxMs" || key == "over33" || key == "skipped"))
                    sb.AppendLine($"  {key}: 평균 {F(avg)}, 최대 {F(m.Max)}");
            }
        }
        sb.AppendLine("NETWORK/GPU 수치만으로 병목 원인을 확정할 수 없습니다.");
        report.Text = sb.ToString();
        var latest = snapshot.LatestPacing;
        if (latest == null) { diagnosis.Text = "PACING 기록 없음 — 로그 형식과 기록 설정을 확인하세요."; return; }
        var notes = new List<string>();
        if (latest.TryGetValue("fps", out var fps)) notes.Add($"최근 FPS {F(fps)}");
        if (latest.TryGetValue("p99Ms", out var p99))
        {
            notes.Add($"p99 {F(p99)}ms");
            if (p99 > 33.3) notes.Add("주의: 느린 프레임 관찰");
        }
        if (latest.TryGetValue("over33", out var over33) && over33 > 0) notes.Add($"33ms 초과 {F(over33)}회");
        if (latest.TryGetValue("skipped", out var skipped) && skipped > 0) notes.Add($"스킵 {F(skipped)}회");
        diagnosis.Text = "최근 PACING 집계 | " + string.Join("  ·  ", notes);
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
