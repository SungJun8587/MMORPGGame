using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Single shared probe, current snapshot and bounded in-memory transition history.</summary>
internal sealed class RedisHeartbeatMonitorDialog : Form
{
    private readonly string root;
    private ServerHeartbeatProbe.Options? options;
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, RowHeadersVisible = false };
    private readonly Label message = new() { Dock = DockStyle.Bottom, Height = 52, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly System.Windows.Forms.Timer timer = new();
    private readonly Button refresh = new() { Text = "지금 조회", AutoSize = true };
    private readonly Button reload = new() { Text = "설정 다시 읽기", AutoSize = true };
    private readonly CheckBox automatic = new() { Text = "자동 갱신", Checked = true, AutoSize = true, Margin = new Padding(8, 8, 3, 0) };
    private readonly ListBox history = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly Dictionary<string, string> previous = new(StringComparer.Ordinal);
    private CancellationTokenSource? query;
    private bool closed;

    public RedisHeartbeatMonitorDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "Redis 서버 생존 모니터";
        Width = 1190; Height = 660; MinimumSize = new Size(800, 420); StartPosition = FormStartPosition.CenterParent;
        foreach (var (key, title) in new[] { ("key", "Redis Key"), ("status", "TTL 상태"), ("ttl", "남은 TTL"), ("pid", "PID"),
            ("instance", "Instance ID"), ("host", "Host"), ("last", "갱신 시각 (원본)"), ("detail", "판정 근거") }) grid.Columns.Add(key, title);
        grid.Columns["key"]!.FillWeight = 140; grid.Columns["detail"]!.FillWeight = 200;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        bar.Controls.AddRange(new Control[] { refresh, reload, automatic });
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var current = new TabPage("현재 상태"); current.Controls.Add(grid); tabs.TabPages.Add(current);
        var changes = new TabPage("상태 변화 (이번 실행)"); changes.Controls.Add(history); tabs.TabPages.Add(changes);
        Controls.Add(tabs); Controls.Add(message); Controls.Add(bar);
        ToolTheme.Apply(this);
        refresh.Click += async (_, _) => await UpdateAsync();
        reload.Click += async (_, _) => { LoadOptions(); await UpdateAsync(); };
        automatic.CheckedChanged += (_, _) => { if (automatic.Checked && options != null && !closed) timer.Start(); else { timer.Stop(); if (query == null) message.Text = "자동 갱신 일시 정지 | 표는 마지막 조회 시점의 관측값입니다."; } };
        timer.Tick += async (_, _) => await UpdateAsync();
        Shown += async (_, _) => { LoadOptions(); await UpdateAsync(); };
        FormClosed += (_, _) => { closed = true; query?.Cancel(); timer.Stop(); timer.Dispose(); };
    }

    private void LoadOptions()
    {
        if (query != null || closed) return;
        timer.Stop(); options = null; previous.Clear(); history.Items.Clear(); grid.Rows.Clear();
        try
        {
            options = ServerHeartbeatProbe.Load(root);
            timer.Interval = options.RefreshSeconds * 1000;
            foreach (string key in options.Keys) grid.Rows.Add(key, "조회 전", "-", "-", "-", "-", "-", "-");
            message.Text = $"Redis {options.Host}:{options.Port} / DB {options.Database} / {options.RefreshSeconds}초 간격";
            if (automatic.Checked) timer.Start();
            refresh.Enabled = true;
        }
        catch (Exception ex) { message.Text = "설정 오류: " + ex.Message; refresh.Enabled = false; }
    }

    private void Transition(string key, string state)
    {
        if (!previous.TryGetValue(key, out var old) || old != state)
        {
            history.Items.Insert(0, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {key} | {old ?? "조회 전"} → {state}");
            while (history.Items.Count > 200) history.Items.RemoveAt(history.Items.Count - 1);
        }
        previous[key] = state;
    }

    private async Task UpdateAsync()
    {
        if (query != null || closed || options == null) return;
        var settings = options;
        using var source = new CancellationTokenSource();
        query = source; refresh.Enabled = reload.Enabled = false;
        try
        {
            var snapshot = await ServerHeartbeatProbe.QueryAsync(settings, source.Token);
            if (closed || IsDisposed) return;
            int live = 0, low = 0;
            foreach (DataGridViewRow row in grid.Rows)
            {
                string key = Convert.ToString(row.Cells[0].Value) ?? "";
                var r = snapshot.Results[key]; if (r.LiveTtl) live++; if (r.Status == "만료 임박") low++;
                row.Cells[1].Value = r.Status; row.Cells[2].Value = r.Ttl; row.Cells[3].Value = r.Pid; row.Cells[4].Value = r.Instance;
                row.Cells[5].Value = r.Host; row.Cells[6].Value = r.LastHeartbeat; row.Cells[7].Value = r.Detail;
                row.Cells[1].Style.ForeColor = r.Status == "TTL 유효" ? Color.DarkGreen : r.Status == "만료 임박" ? Color.DarkGoldenrod : Color.Firebrick;
                Transition(key, r.Status);
            }
            message.Text = $"{snapshot.CheckedAt:yyyy-MM-dd HH:mm:ss} | Redis {settings.Host}:{settings.Port} DB {settings.Database} | TTL 유효 {live}/{grid.Rows.Count} (임박 {low}) | 전체 조회 {snapshot.ElapsedMs:F0}ms\nTTL은 서버 가용성·소유권과 별개의 간접 신호입니다.";
        }
        catch (Exception ex)
        {
            if (closed || IsDisposed) return;
            foreach (DataGridViewRow row in grid.Rows)
            {
                row.Cells[1].Value = "조회 불가";
                for (int i = 2; i < row.Cells.Count; i++) row.Cells[i].Value = "-";
                row.Cells[1].Style.ForeColor = Color.Firebrick;
                Transition(Convert.ToString(row.Cells[0].Value) ?? "", "조회 불가");
            }
            message.Text = $"{DateTime.Now:HH:mm:ss} Redis 조회 실패 (상태 미확인): " + (ex is OperationCanceledException ? "요청 시간 초과" : ex.Message);
        }
        finally { query = null; if (!closed && !IsDisposed) { refresh.Enabled = options != null; reload.Enabled = true; } }
    }
}
