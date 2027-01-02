using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LiveLogDialog : Form
{
    private readonly string root;
    private readonly ComboBox sources = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 620 };
    private readonly ComboBox level = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly TextBox search = new() { Width = 220 };
    private readonly CheckBox follow = new() { Text = "자동 스크롤", Checked = true, AutoSize = true };
    private readonly RichTextBox output = new() { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, Font = new Font("Consolas", 10) };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 28 };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly CancellationTokenSource stop = new();
    private readonly List<(string Level, string Text)> lines = new();
    private bool busy, paused, closing;
    private long offset = -1;
    private string pending = "";
    private bool skipPartial;
    private Decoder decoder = Encoding.UTF8.GetDecoder();
    private DateTime creation;
    private const int MaxLines = 2000;
    private const int MaxRead = 65536;
    private sealed record Choice(string Path) { public override string ToString() => Path; }
    internal LiveLogDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "실시간 로그 모니터링"; Size = new Size(1200, 780); MinimumSize = new Size(800, 480); StartPosition = FormStartPosition.CenterParent;
        level.Items.AddRange(new object[] { "전체", "ERROR", "WARNING", "INFO", "DEBUG", "TRACE", "기타" }); level.SelectedIndex = 0;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 82, AutoScroll = true, Padding = new Padding(6) };
        Button Add(string text, Action action) { var b = new Button { Text = text, AutoSize = true, Height = 30 }; b.Click += (_, _) => action(); bar.Controls.Add(b); return b; }
        bar.Controls.Add(sources); Add("파일 목록 갱신", () => _ = Discover());
        Add("파일 선택", () => { using var d = new OpenFileDialog { Filter = "로그 파일|*.log;*.txt|모든 파일|*.*" }; if (d.ShowDialog(this) == DialogResult.OK) SelectPath(d.FileName); });
        var pause = Add("일시 정지", () => { paused = !paused; }); pause.Click += (_, _) => pause.Text = paused ? "재개" : "일시 정지";
        Add("화면 지우기", () => { lines.Clear(); Render(); });
        bar.Controls.Add(level); bar.Controls.Add(new Label { Text = "검색", AutoSize = true }); bar.Controls.Add(search); bar.Controls.Add(follow);
        Controls.Add(output); Controls.Add(bar); Controls.Add(status);
        sources.SelectedIndexChanged += (_, _) => { Reset(); };
        level.SelectedIndexChanged += (_, _) => Render(); search.TextChanged += (_, _) => Render();
        timer.Tick += async (_, _) => await Poll();
        Shown += async (_, _) => { await Discover(); if (!closing) timer.Start(); };
        FormClosed += (_, _) => { closing = true; timer.Stop(); timer.Dispose(); stop.Cancel(); if (!busy) stop.Dispose(); };
        StudioTheme.Apply(this);
    }
    private void Reset() { offset = -1; pending = ""; skipPartial = false; decoder = Encoding.UTF8.GetDecoder(); lines.Clear(); Render(); }
    private void SelectPath(string path)
    {
        var existing = sources.Items.Cast<Choice>().FirstOrDefault(x => StringComparer.OrdinalIgnoreCase.Equals(x.Path, path));
        if (existing == null) { existing = new Choice(path); sources.Items.Add(existing); }
        sources.SelectedItem = existing;
    }
    private async Task Discover()
    {
        if (busy || closing) return; busy = true;
        try
        {
            var paths = await Task.Run(() => LiveLogDiscovery.Find(root, stop.Token, 500, false), stop.Token);
            if (closing) return;
            string? current = (sources.SelectedItem as Choice)?.Path;
            sources.Items.Clear(); foreach (string p in paths) sources.Items.Add(new Choice(p));
            if (current != null) SelectPath(current); else if (sources.Items.Count > 0) sources.SelectedIndex = 0;
            status.Text = $"최근 로그 최대 500개: {paths.Length}개 · 파일 선택 후 실시간 조회";
        }
        catch (Exception ex) { if (!closing) status.Text = ex.Message; }
        finally { busy = false; if (closing) stop.Dispose(); }
    }
    private async Task Poll()
    {
        if (busy || paused || closing || sources.SelectedItem is not Choice selected) return;
        busy = true;
        try
        {
            long start = offset; DateTime previous = creation;
            var result = await Task.Run(() => {
                LogStorageService.CheckNoLinks(Path.GetDirectoryName(selected.Path)!);
                if ((File.GetAttributes(selected.Path) & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 파일은 지원하지 않습니다.");
                using var stream = new FileStream(selected.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var stamp = File.GetCreationTimeUtc(selected.Path);
                bool reset = start < 0 || start > stream.Length || stamp != previous;
                long pos = reset ? Math.Max(0, stream.Length - MaxRead) : start;
                bool partial = false;
                if (reset && pos > 0) { stream.Position = pos - 1; partial = stream.ReadByte() != 10; }
                stream.Position = pos;
                var bytes = new byte[MaxRead]; int count = stream.Read(bytes, 0, bytes.Length);
                return (bytes, count, end: stream.Position, stamp, reset, partial);
            }, stop.Token);
            if (closing || !ReferenceEquals(sources.SelectedItem, selected)) return;
            if (result.reset) { Reset(); skipPartial = result.partial; }
            creation = result.stamp; offset = result.end;
            if (result.count > 0)
            {
                var chars = new char[Encoding.UTF8.GetMaxCharCount(result.count)];
                int n = decoder.GetChars(result.bytes, 0, result.count, chars, 0, false);
                string text = pending + new string(chars, 0, n); var parts = text.Split('\n');
                int previousCount = lines.Count;
                for (int i = 0; i < parts.Length - 1; i++) {
                    if (skipPartial) { skipPartial = false; continue; }
                    string line = parts[i].TrimEnd('\r').TrimStart('\uFEFF');
                    if (line.Length > 4096) line = line[..4096] + " …";
                    lines.Add((Classify(selected.Path, line), line));
                }
                pending = parts[^1]; if (pending.Length > 8192) { pending = ""; skipPartial = true; }
                if (lines.Count > MaxLines) { lines.RemoveRange(0, lines.Count - MaxLines); Render(); }
                else if (lines.Count > previousCount) Render(appendFrom: previousCount);
            }
            status.Text = $"실시간 조회 · {lines.Count:N0}줄 / 최대 {MaxLines:N0}줄 · {offset:N0} bytes";
        }
        catch (Exception ex) { if (!closing) status.Text = "읽기 대기: " + ex.Message; }
        finally { busy = false; if (closing) stop.Dispose(); }
    }
    private static string Classify(string path, string line) => LogStreamAnalysis.Level(path, line);
    private void Render(int? appendFrom = null)
    {
        if (closing) return;
        int old = output.SelectionStart; if (!appendFrom.HasValue) output.Clear();
        else { output.SelectionStart = output.TextLength; output.SelectionLength = 0; }
        var filtered = lines.Skip(appendFrom ?? 0).Where(item => (level.Text == "전체" || level.Text == item.Level) &&
            (search.Text.Length == 0 || item.Text.Contains(search.Text, StringComparison.OrdinalIgnoreCase)));
        var block = new StringBuilder(); string? current = null;
        void FlushBlock()
        {
            if (block.Length == 0) return;
            output.SelectionColor = current switch { "ERROR" => Color.IndianRed, "WARNING" => Color.DarkOrange, "DEBUG" => Color.SteelBlue, "TRACE" => Color.Gray, _ => output.ForeColor };
            output.AppendText(block.ToString()); block.Clear();
        }
        foreach (var item in filtered)
        {
            if (current != item.Level) { FlushBlock(); current = item.Level; }
            block.AppendLine(item.Text);
        }
        FlushBlock();
        output.SelectionStart = follow.Checked ? output.TextLength : Math.Min(old, output.TextLength); output.ScrollToCaret();
    }
}
