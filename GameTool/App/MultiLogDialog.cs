using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class MultiLogDialog : Form
{
    private readonly string root;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, VirtualMode = true };
    private readonly TextBox query = new() { Width = 220 };
    private readonly ComboBox level = new() { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 32 };
    private readonly Dictionary<string, LogFileCursor> cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Entry> entries = new();
    private Entry[] visible = Array.Empty<Entry>();
    private readonly CancellationTokenSource stop = new();
    private long dropped;
    private bool busy, paused, closed;
    private int ticks;
    private string[] paths = Array.Empty<string>();
    private sealed record Entry(DateTime Time, bool Estimated, string Source, string Level, string Message, string Path);
    private sealed class LogFileCursor
    {
        internal long Offset = -1;
        internal DateTime Creation;
        internal Decoder Decoder = Encoding.UTF8.GetDecoder();
        internal string Pending = "";
        internal bool Skip;
    }
    internal MultiLogDialog(string repositoryRoot)
    {
        root = repositoryRoot; Text = "다중 로그 모니터링 및 장애 분석"; Size = new Size(1250, 800); MinimumSize = new Size(850, 500);
        StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 70, AutoScroll = true, Padding = new Padding(6) };
        Button Add(string text, Action action) { var b = new Button { Text = text, AutoSize = true }; b.Click += (_, _) => action(); bar.Controls.Add(b); return b; }
        var pause = Add("일시 정지", () => paused = !paused); pause.Click += (_, _) => pause.Text = paused ? "재개" : "일시 정지";
        Add("파일 재검색", () => { if (!busy) { ticks = 0; _ = Poll(); } });
        Add("화면 지우기", () => { if (!busy) { entries.Clear(); dropped = 0; Render(); } });
        Add("오류 통계 / 추세", ShowStatistics);
        Add("보고서 내보내기", ExportReport);
        level.Items.AddRange(new object[] { "전체", "ERROR", "WARNING", "INFO", "DEBUG", "TRACE", "기타" }); level.SelectedIndex = 0;
        bar.Controls.Add(level); bar.Controls.Add(query);
        foreach (string title in new[] { "시간 (로컬)", "서버 / 앱", "레벨", "메시지", "파일" }) grid.Columns.Add(title, title);
        grid.Columns[3].FillWeight = 300; grid.Columns[4].FillWeight = 180;
        grid.CellValueNeeded += (_, e) => { if (e.RowIndex < 0 || e.RowIndex >= visible.Length) return; var row = visible[e.RowIndex];
            e.Value = e.ColumnIndex switch { 0 => (row.Estimated ? "~ " : "") + row.Time.ToString("yyyy-MM-dd HH:mm:ss.fff"), 1 => row.Source, 2 => row.Level, 3 => row.Message, 4 => row.Path, _ => "" }; };
        grid.CellFormatting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= visible.Length || e.CellStyle is not DataGridViewCellStyle style) return;
            style.ForeColor = visible[e.RowIndex].Level switch { "ERROR" => Color.IndianRed, "WARNING" => Color.DarkOrange, "DEBUG" => Color.SteelBlue, _ => grid.ForeColor };
        };
        Controls.Add(grid); Controls.Add(bar); Controls.Add(status);
        level.SelectedIndexChanged += (_, _) => Render(); query.TextChanged += (_, _) => Render();
        timer.Tick += async (_, _) => await Poll(); Shown += async (_, _) => { await Poll(); if (!closed) timer.Start(); };
        FormClosed += (_, _) => { closed = true; timer.Stop(); timer.Dispose(); stop.Cancel(); if (!busy) stop.Dispose(); };
        StudioTheme.Apply(this);
    }
    private string[] Discover() => LiveLogDiscovery.Find(root, stop.Token, 96, true);
    private static Entry Parse(string path, string line)
    {
        DateTime? time = LogStreamAnalysis.LocalTime(line);
        return new Entry(time ?? DateTime.Now, !time.HasValue, LogStreamAnalysis.Source(path), LogStreamAnalysis.Level(path, line), line, path);
    }
    private static void Read(string path, LogFileCursor c, List<Entry> batch)
    {
        LogStorageService.CheckNoLinks(Path.GetDirectoryName(path)!);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var stamp = File.GetCreationTimeUtc(path);
        if (c.Offset < 0 || c.Offset > stream.Length || stamp != c.Creation)
        {
            c.Offset = Math.Max(0, stream.Length - 16384);
            c.Skip = false; if (c.Offset > 0) { stream.Position = c.Offset - 1; c.Skip = stream.ReadByte() != 10; } c.Pending = ""; c.Decoder = Encoding.UTF8.GetDecoder(); c.Creation = stamp;
        }
        stream.Position = c.Offset;
        var bytes = new byte[16384]; int n = stream.Read(bytes, 0, bytes.Length); c.Offset = stream.Position;
        if (n == 0) return;
        var chars = new char[Encoding.UTF8.GetMaxCharCount(n)]; int count = c.Decoder.GetChars(bytes, 0, n, chars, 0, false);
        var parts = (c.Pending + new string(chars, 0, count)).Split('\n');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (c.Skip) { c.Skip = false; continue; }
            string line = parts[i].TrimEnd('\r').TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (line.Length > 4096) line = line[..4096] + " …";
            batch.Add(Parse(path, line));
        }
        c.Pending = parts[^1]; if (c.Pending.Length > 8192) { c.Pending = ""; c.Skip = true; }
    }
    private async Task Poll()
    {
        if (busy || paused || closed) return; busy = true;
        try
        {
            var result = await Task.Run(() => {
                if (ticks++ % 5 == 0) paths = Discover();
                // Retain bounded cursor history to avoid replay when a rotated file briefly leaves the active set.
                if (cursors.Count > 512) foreach (var key in cursors.Keys.Where(k => !paths.Contains(k, StringComparer.OrdinalIgnoreCase)).Take(cursors.Count - 512).ToArray()) cursors.Remove(key);
                var batch = new List<Entry>(); int failures = 0; long discarded = 0;
                foreach (string path in paths)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (!cursors.TryGetValue(path, out var c)) cursors[path] = c = new LogFileCursor();
                    try { Read(path, c, batch); } catch (IOException) { failures++; } catch (UnauthorizedAccessException) { failures++; }
                    if (batch.Count > 5000) { discarded += batch.Count - 5000; batch.RemoveRange(0, batch.Count - 5000); }
                }
                return (batch, failures, discarded, count: paths.Length);
            });
            if (closed) return;
            dropped += result.discarded; entries.AddRange(result.batch); if (entries.Count > 5000) { dropped += entries.Count - 5000; entries.RemoveRange(0, entries.Count - 5000); }
            if (result.batch.Count > 0) Render();
            status.Text = $"파일 {result.count}개 · 읽기 실패 {result.failures}개 · 최근 {entries.Count:N0}줄 · 보관 초과 {dropped:N0}줄 제외 · ~ 수집 시각 · 통계는 화면 보관 범위 기준";
        }
        catch (Exception ex) { if (!closed) status.Text = ex.Message; }
        finally { busy = false; if (closed) stop.Dispose(); }
    }
    private void Render()
    {
        if (closed) return;
        visible = entries.Where(e => (level.Text == "전체" || e.Level == level.Text) &&
            (e.Message.Contains(query.Text, StringComparison.OrdinalIgnoreCase) || e.Source.Contains(query.Text, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Time).Take(2000).ToArray();
        grid.RowCount = visible.Length;
        grid.Invalidate();
    }
    private async void ExportReport()
    {
        using var picker = new SaveFileDialog { Filter = "HTML 보고서|*.html|CSV|*.csv|JSON|*.json", FileName = "incident-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), OverwritePrompt = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, "최근 수집 로그 전체(최대 5,000줄)를 내보냅니다. 일반적인 인증 정보는 마스킹하지만 모든 민감정보를 제거하지는 못합니다. 계속하시겠습니까?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        var snapshot = entries.Select(e => new LogExportService.Row(e.Time, e.Estimated, e.Source, e.Level, e.Message, e.Path)).ToArray();
        string destination = picker.FileName;
        try { await Task.Run(() => LogExportService.Report(destination, snapshot)); if (!closed) status.Text = "보고서 저장 완료: " + destination; }
        catch (Exception ex) { if (!closed) MessageBox.Show(this, ex.Message, Text); }
    }
    private void ShowStatistics()
    {
        var errors = entries.Where(e => e.Level == "ERROR" || e.Level == "WARNING").ToArray();
        var text = new StringBuilder("최근 수집 로그 기준 (전체 운영 통계 아님)\r\n\r\n[서버별]\r\n");
        foreach (var g in entries.GroupBy(e => e.Source).OrderBy(g => g.Key)) text.AppendLine($"{g.Key}: 전체 {g.Count()} / 오류 {g.Count(e => e.Level == "ERROR")} / 경고 {g.Count(e => e.Level == "WARNING")}");
        text.AppendLine("\r\n[시간대별 오류 추세 / 5분 단위, ~ 시각 포함]");
        foreach (var g in errors.GroupBy(e => e.Time.AddTicks(-(e.Time.Ticks % TimeSpan.FromMinutes(5).Ticks))).OrderBy(g => g.Key).TakeLast(48)) text.AppendLine($"{g.Key:MM-dd HH:mm}  {new string('■', Math.Min(40, g.Count()))} {g.Count()}");
        text.AppendLine("\r\n[반복 오류 / 동일 메시지 기준]");
        foreach (var g in errors.GroupBy(e => (e.Source, e.Level, Message: Regex.Replace(e.Message, @"^\[?\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\]?\s*", ""))).OrderByDescending(g => g.Count()).Take(50)) text.AppendLine($"{g.Count()}회 | {g.Key.Source} | {g.Key.Level} | {g.Key.Message}");
        using var dialog = new Form { Text = "로그 통계 및 반복 오류", Size = new Size(1000, 650), StartPosition = FormStartPosition.CenterParent };
        dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Text = text.ToString() });
        StudioTheme.Apply(dialog); dialog.ShowDialog(this);
    }
}
