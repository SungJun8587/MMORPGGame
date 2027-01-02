using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class UnifiedPerformanceDialog : Form
{
    private readonly UnifiedPerformanceSampler sampler;
    private readonly Queue<UnifiedPerformanceSampler.Snapshot> history = new();
    private readonly DataGridView grid = Grid(), frames = Grid(), trend = Grid();
    private readonly TrendPlot plot = new() { Dock = DockStyle.Fill };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label info = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly CheckBox auto = new() { Text = "3초 자동 갱신", Checked = true, AutoSize = true, Margin = new Padding(8, 9, 0, 0) };
    private readonly CheckBox localOnly = new() { Text = "저장소 경로만 표시", AutoSize = true, Margin = new Padding(8, 9, 0, 0) };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    private readonly Button refresh = ButtonOf("지금 갱신"), export = ButtonOf("샘플 JSON 저장"), reset = ButtonOf("이력 지우기");
    private readonly CancellationTokenSource lifetime = new();
    private bool busy, rebuilding, closing;
    private static Button ButtonOf(string title) => new() { Text = title, AutoSize = true, Height = 32 };
    private static DataGridView Grid() => new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private static string Format(double? d) => d.HasValue ? d.Value.ToString("0.0", CultureInfo.InvariantCulture) : "—";
    internal UnifiedPerformanceDialog(string repositoryRoot)
    {
        sampler = new UnifiedPerformanceSampler(repositoryRoot);
        Text = "통합 성능 모니터"; Size = new Size(1280, 810); MinimumSize = new Size(920, 600);
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        var detail = ButtonOf("상세 프레임 분석");
        bar.Controls.AddRange(new Control[] { refresh, auto, localOnly, reset, export, detail }); layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(info, 0, 1);
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 52)); split.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        void Columns(DataGridView g, params (string Name, string Label, float Weight)[] columns)
        { foreach (var c in columns) { int index = g.Columns.Add(c.Name, c.Label); g.Columns[index].FillWeight = c.Weight; } }
        Columns(grid, ("role","프로그램",24), ("pid","PID",12), ("scope","경로 구분",24), ("cpu","CPU %",14), ("ws","작업 집합 MiB",21),
            ("private","Private MiB",20), ("state","관측 상태",25), ("path","실행 경로",60));
        Columns(frames, ("pid","PID",12), ("fps","FPS",12), ("low","1% low",14), ("p95","p95 ms",14), ("p99","p99 ms",14), ("max","max ms",14),
            ("over33",">33ms",12), ("skip","스킵",12), ("state","로그 상태",38), ("write","파일 갱신",25), ("file","로그 경로",52));
        Columns(trend, ("time","측정 시각",22), ("cpu","CPU %",18), ("ws","작업 집합 MiB",26), ("private","Private MiB",24), ("state","상태",30));
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var framePage = new TabPage("GameViewer 프레임 (로그 기반)"); framePage.Controls.Add(frames); tabs.TabPages.Add(framePage);
        var trendPage = new TabPage("선택 프로세스 샘플 이력");
        var trendLayout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        trendLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 126)); trendLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        trendLayout.Controls.Add(plot, 0, 0); trendLayout.Controls.Add(trend, 0, 1);
        trendPage.Controls.Add(trendLayout); tabs.TabPages.Add(trendPage);
        split.Controls.Add(grid, 0, 0); split.Controls.Add(tabs, 0, 1); layout.Controls.Add(split, 0, 2); layout.Controls.Add(status, 0, 3); Controls.Add(layout);
        ToolTheme.Apply(this);
        grid.SelectionChanged += (_, _) => { if (!rebuilding) ShowTrend(); };
        refresh.Click += async (_, _) => await RefreshAsync();
        timer.Tick += async (_, _) => await RefreshAsync();
        auto.CheckedChanged += (_, _) => { timer.Enabled = auto.Checked && !closing; };
        localOnly.CheckedChanged += (_, _) => Populate();
        reset.Click += (_, _) => { history.Clear(); Populate(); status.Text = "메모리 이력 초기화"; };
        export.Click += (_, _) => Export();
        detail.Click += (_, _) => { using var dialog = new ClientFrameAnalysisDialog(repositoryRoot); dialog.ShowDialog(this); };
        Shown += async (_, _) => { timer.Start(); await RefreshAsync(); };
        FormClosing += (_, e) =>
        {
            closing = true; timer.Stop(); lifetime.Cancel();
            if (busy) { e.Cancel = true; status.Text = "진행 중인 샘플 취소 후 닫아 주세요."; }
        };
        FormClosed += (_, _) => { timer.Dispose(); lifetime.Dispose(); };
    }

    private async Task RefreshAsync()
    {
        if (busy || closing) return;
        busy = true; refresh.Enabled = false;
        try
        {
            var sample = await Task.Run(() => sampler.Sample(lifetime.Token), lifetime.Token);
            if (closing || IsDisposed) return;
            history.Enqueue(sample);
            while (history.Count > 120) history.Dequeue();
            Populate();
            status.Text = $"{sample.At:HH:mm:ss} | 관측 {sample.Processes.Length}개 | 이력 {history.Count}/120 | " +
                (sample.Notes.Length > 0 ? string.Join(" / ", sample.Notes.Take(2).Select(IncidentAnalysisService.Redact)) : "로컬 apphost 이름 기준 · dotnet 호스트/원격 서버 미포함");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing && !IsDisposed) { grid.Rows.Clear(); frames.Rows.Clear(); trend.Rows.Clear(); plot.Samples = Array.Empty<UnifiedPerformanceSampler.ProcessSample>(); info.Text = "현재 샘플 조회 실패"; status.Text = "조회 실패: " + IncidentAnalysisService.Redact(ex.Message); } }
        finally
        {
            busy = false;
            if (!IsDisposed && !closing) refresh.Enabled = true;
            else if (!IsDisposed && closing && IsHandleCreated) BeginInvoke(new Action(Close));
        }
    }

    private UnifiedPerformanceSampler.ProcessSample? Selected() => grid.CurrentRow?.Tag as UnifiedPerformanceSampler.ProcessSample;
    private void Populate()
    {
        var selected = Selected();
        rebuilding = true;
        try
        {
            grid.Rows.Clear(); frames.Rows.Clear(); trend.Rows.Clear();
            if (history.Count == 0) { info.Text = "샘플 없음"; return; }
            var sample = history.Last();
            var visible = sample.Processes.Where(p => !localOnly.Checked || p.Location == "저장소 경로").ToArray();
            foreach (var p in visible)
            {
                int i = grid.Rows.Add(p.Role, p.Pid, p.Location, Format(p.Cpu), Format(p.WorkingMiB), Format(p.PrivateMiB), p.State, p.Path);
                grid.Rows[i].Tag = p;
                if (selected != null && p.Pid == selected.Pid && p.StartedUtc == selected.StartedUtc) grid.CurrentCell = grid.Rows[i].Cells[0];
            }
            var pids = visible.Where(p => p.Role == "GameViewer").Select(p => p.Pid).ToHashSet();
            foreach (var f in sample.Frames.Where(f => pids.Contains(f.Pid)))
                frames.Rows.Add(f.Pid, Format(f.Fps), Format(f.Low1), Format(f.P95), Format(f.P99), Format(f.Max),
                    Format(f.Over33), Format(f.Skipped), f.State, f.FileWriteUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "—", f.File);
            info.Text = $"서버 {visible.Count(p => p.Role.EndsWith("Server", StringComparison.Ordinal))} | GameViewer {visible.Count(p => p.Role == "GameViewer")} | GameTool {visible.Count(p => p.Role == "GameTool")}  — CPU: 논리 프로세서 기준, —: 미확인 (0 아님). 경로 구분은 소유권 아님.";
        }
        finally { rebuilding = false; ShowTrend(); }
    }

    private void ShowTrend()
    {
        trend.Rows.Clear();
        var current = Selected();
        if (current?.StartedUtc == null) { plot.Samples = Array.Empty<UnifiedPerformanceSampler.ProcessSample>(); return; }
        var samples = history.SelectMany(s => s.Processes).Where(p => p.Pid == current.Pid && p.StartedUtc == current.StartedUtc).ToArray();
        plot.Samples = samples;
        foreach (var p in samples.Reverse())
            trend.Rows.Add(p.Time.ToString("HH:mm:ss"), Format(p.Cpu), Format(p.WorkingMiB), Format(p.PrivateMiB), p.State);
    }
    private sealed class TrendPlot : Control
    {
        private UnifiedPerformanceSampler.ProcessSample[] samples = Array.Empty<UnifiedPerformanceSampler.ProcessSample>();
        internal UnifiedPerformanceSampler.ProcessSample[] Samples { set { samples = value; Invalidate(); } }
        internal TrendPlot() { DoubleBuffered = true; ResizeRedraw = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 180 || Height < 60) return;
            using var axis = new Pen(Color.FromArgb(152, 168, 187));
            using var cpuPen = new Pen(Color.FromArgb(42, 113, 191), 2);
            using var ramPen = new Pen(Color.FromArgb(23, 137, 111), 2);
            void Draw(int x, int w, string title, double ceiling, Func<UnifiedPerformanceSampler.ProcessSample, double?> metric, Pen pen)
            {
                var rect = new Rectangle(x + 6, 24, Math.Max(1, w - 18), Math.Max(1, Height - 36));
                TextRenderer.DrawText(e.Graphics, title, Font, new Point(x + 6, 3), ForeColor);
                e.Graphics.DrawRectangle(axis, rect);
                if (samples.Length == 0) return;
                double span = Math.Max(1, (samples[^1].Time - samples[0].Time).TotalSeconds);
                PointF? last = null; DateTimeOffset? lastAt = null;
                foreach (var sample in samples)
                {
                    var v = metric(sample);
                    if (!v.HasValue) { last = null; lastAt = null; continue; }
                    var point = new PointF(rect.Left + (float)(Math.Clamp((sample.Time - samples[0].Time).TotalSeconds / span, 0, 1) * rect.Width),
                        rect.Bottom - (float)(Math.Clamp(v.Value / ceiling, 0, 1) * rect.Height));
                    if (last.HasValue && lastAt.HasValue && sample.Time - lastAt.Value <= TimeSpan.FromSeconds(10)) e.Graphics.DrawLine(pen, last.Value, point);
                    else e.Graphics.DrawEllipse(pen, point.X - 1, point.Y - 1, 2, 2);
                    last = point; lastAt = sample.Time;
                }
            }
            double memoryScale = Math.Max(1, samples.Select(s => s.WorkingMiB ?? 0).DefaultIfEmpty().Max());
            int half = Width / 2;
            Draw(0, half, "CPU %  |  0–100", 100, s => s.Cpu, cpuPen);
            Draw(half, Width - half, $"작업 집합 MiB  |  0–{memoryScale:N1}", memoryScale, s => s.WorkingMiB, ramPen);
        }
    }

    private void Export()
    {
        if (history.Count == 0) { MessageBox.Show(this, "샘플이 없습니다."); return; }
        if (MessageBox.Show(this, "실행 경로, PID 및 프레임 로그 경로가 포함됩니다. 공유 전에 민감한 경로를 확인하세요.", "JSON 저장", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        using var picker = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "GameTool-PerformanceSamples.json" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(picker.FileName, JsonSerializer.Serialize(history.ToArray(), new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }
}
