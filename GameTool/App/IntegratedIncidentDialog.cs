using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only runtime incident overview; detailed compiler/frame analysis remains available.</summary>
internal sealed class IntegratedIncidentDialog : Form
{
    private readonly string root;
    private readonly HashSet<string> extra = new(StringComparer.OrdinalIgnoreCase);
    private IncidentAnalysisService.ScanResult? snapshot;
    private IncidentAnalysisService.Incident[] filtered = Array.Empty<IncidentAnalysisService.Incident>();
    private readonly ComboBox category = new() { Width = 150, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox level = new() { Width = 96, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox search = new() { Width = 225, PlaceholderText = "코드·메시지·로그 파일 검색" };
    private readonly DataGridView events = Grid(), repeated = Grid();
    private readonly TextBox notes = new() { ReadOnly = true, Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly TextBox detail = new() { ReadOnly = true, Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 42, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button scan = MakeButton("새로 분석"), cancel = MakeButton("중지"), add = MakeButton("로그 파일 추가"),
        clear = MakeButton("추가 파일 해제"), export = MakeButton("검색 결과 JSON 저장"), open = MakeButton("선택 로그 열기");
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private CancellationTokenSource? active;

    internal IntegratedIncidentDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "통합 오류 분석";
        Size = new Size(1250, 780); MinimumSize = new Size(850, 530); StartPosition = FormStartPosition.CenterParent;
        category.Items.AddRange(new object[] { "전체", "서버", "서버 장애", "서버 종료", "클라이언트", "GameTool", "빌드·테스트", "직접 선택" });
        category.SelectedIndex = 0;
        level.Items.AddRange(new object[] { "전체", "오류", "경고", "확인" }); level.SelectedIndex = 0;
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 88, Padding = new Padding(8), AutoScroll = true, WrapContents = true };
        Button compiler = MakeButton("빌드 오류 상세"), frame = MakeButton("클라이언트 프레임"), runner = MakeButton("GameTool 실행 로그");
        top.Controls.AddRange(new Control[] { category, level, search, scan, cancel, add, clear, export, open, compiler, frame, runner });
        foreach (var (key, title) in new[] { ("time", "기록 시각 / 근거"), ("category", "대상"), ("level", "수준"), ("code", "코드"), ("message", "관측 내용"), ("file", "로그 파일") })
            events.Columns.Add(key, title);
        events.Columns["time"]!.FillWeight = 160; events.Columns["message"]!.FillWeight = 300; events.Columns["file"]!.FillWeight = 150;
        foreach (var (key, title) in new[] { ("count", "관측 횟수"), ("category", "대상"), ("level", "수준"), ("code", "코드"), ("message", "동일 메시지"), ("last", "최근 기록") })
            repeated.Columns.Add(key, title);
        repeated.Columns["message"]!.FillWeight = 330; repeated.Columns["last"]!.FillWeight = 150;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        var eventPage = new TabPage("사건 목록"); eventPage.Controls.Add(events); tabs.TabPages.Add(eventPage);
        var groupPage = new TabPage("반복 메시지"); groupPage.Controls.Add(repeated); tabs.TabPages.Add(groupPage);
        var notesPage = new TabPage("조회 범위 / 제한"); notesPage.Controls.Add(notes); tabs.TabPages.Add(notesPage);
        split.Panel1.Controls.Add(tabs); split.Panel2.Controls.Add(detail);
        Controls.Add(split); Controls.Add(status); Controls.Add(top); ToolTheme.Apply(this);
        Shown += async (_, _) => { if (split.Height > 300) split.SplitterDistance = split.Height * 2 / 3; await ScanAsync(); };
        scan.Click += async (_, _) => await ScanAsync();
        cancel.Click += (_, _) => { cancel.Enabled = false; active?.Cancel(); status.Text = "분석 중단 요청…"; };
        category.SelectedIndexChanged += (_, _) => ApplyFilter();
        level.SelectedIndexChanged += (_, _) => ApplyFilter();
        search.TextChanged += (_, _) => ApplyFilter();
        events.SelectionChanged += (_, _) => ShowSelected(events);
        repeated.SelectionChanged += (_, _) => ShowSelected(repeated);
        tabs.SelectedIndexChanged += (_, _) => { if (tabs.SelectedIndex == 0) ShowSelected(events); else if (tabs.SelectedIndex == 1) ShowSelected(repeated); else detail.Clear(); };
        open.Click += (_, _) => OpenSelected();
        export.Click += (_, _) => Export();
        add.Click += async (_, _) =>
        {
            using var picker = new OpenFileDialog { Multiselect = true, Filter = "텍스트 로그|*.log;*.txt" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            foreach (string file in picker.FileNames) if (extra.Count < 60) extra.Add(file);
            await ScanAsync();
        };
        clear.Click += async (_, _) => { extra.Clear(); await ScanAsync(); };
        compiler.Click += (_, _) => { using var dialog = new ExecutionErrorAnalysisDialog(); dialog.ShowDialog(this); };
        frame.Click += (_, _) => { using var dialog = new ClientFrameAnalysisDialog(root); dialog.ShowDialog(this); };
        runner.Click += (_, _) => { using var dialog = new ExecutionLogDashboardDialog(); dialog.ShowDialog(this); };
        FormClosing += (_, e) => { if (active != null) { e.Cancel = true; active.Cancel(); } };
        SetBusy(false);
    }

    private static Button MakeButton(string text) => new() { Text = text, AutoSize = true, Height = 30, MinimumSize = new Size(0, 30) };
    private static DataGridView Grid() => new() { Dock = DockStyle.Fill, ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private void SetBusy(bool busy)
    {
        scan.Enabled = add.Enabled = clear.Enabled = !busy;
        export.Enabled = !busy && snapshot != null && filtered.Length > 0;
        open.Enabled = !busy && snapshot != null;
        cancel.Enabled = busy;
    }

    private async Task ScanAsync()
    {
        if (active != null) return;
        using var source = new CancellationTokenSource(); active = source; SetBusy(true);
        status.Text = "서버·클라이언트·GameTool 로그의 제한된 범위를 읽는 중…";
        try
        {
            var result = await Task.Run(() => IncidentAnalysisService.Scan(root, extra.ToArray(), source.Token), source.Token);
            snapshot = result;
            notes.Text = string.Join(Environment.NewLine, new[] { "기본 조회 위치 (사용자 프로필 로그는 저장소별 구분이 없을 수 있음):", "" }
                .Concat(IncidentAnalysisService.Sources(root).Select(s => s.Category + " | " + s.Directory))
                .Concat(new[] { "", $"직접 추가 파일 {extra.Count}개", "조회 결과 및 한계:" }).Concat(result.Notes));
        }
        catch (OperationCanceledException) { status.Text = "중단됨 | 기존 분석 결과 유지"; return; }
        catch (Exception ex) { status.Text = "분석 실패 (기존 결과 유지): " + ex.Message; return; }
        finally { active = null; SetBusy(false); }
        ApplyFilter();
    }

    private static string At(IncidentAnalysisService.Incident e) => e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + (e.FileTime ? " [파일 수정]" : " [로그]");
    private void ApplyFilter()
    {
        if (snapshot == null || active != null) return;
        string selectedCategory = category.SelectedItem?.ToString() ?? "전체", selectedLevel = level.SelectedItem?.ToString() ?? "전체", query = search.Text.Trim();
        filtered = snapshot.Entries.Where(e => (selectedCategory == "전체" || selectedCategory == e.Category) &&
            (selectedLevel == "전체" || selectedLevel == e.Level) &&
            (query.Length == 0 || (e.Message + " " + e.Code + " " + e.Path).Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        events.Rows.Clear(); repeated.Rows.Clear(); detail.Clear();
        foreach (var e in filtered.Take(2000))
        {
            int index = events.Rows.Add(At(e), e.Category, e.Level, e.Code, e.Message, Path.GetFileName(e.Path));
            events.Rows[index].Tag = e; ColorLevel(events.Rows[index], "level", e.Level);
        }
        foreach (var group in filtered.GroupBy(e => (e.Category, e.Level, e.Code, e.Message))
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(e => e.Time)).Take(1000))
        {
            var last = group.OrderByDescending(e => e.Time).First();
            int index = repeated.Rows.Add(group.Count(), last.Category, last.Level, last.Code, last.Message, At(last));
            repeated.Rows[index].Tag = last; ColorLevel(repeated.Rows[index], "level", last.Level);
        }
        status.Text = $"조회 파일 {snapshot.FilesRead}개 | 읽기 제외/실패 {snapshot.FilesSkipped} | 오류 {snapshot.Entries.Count(e => e.Level == "오류")} | 경고 {snapshot.Entries.Count(e => e.Level == "경고")} | 확인 {snapshot.Entries.Count(e => e.Level == "확인")}\n필터 {filtered.Length}개 (표 최대 2,000 / 그룹 1,000) | 미기록·미검사 상태는 정상으로 판정하지 않음";
        export.Enabled = filtered.Length > 0;
        if (tabs.SelectedIndex == 0) ShowSelected(events); else if (tabs.SelectedIndex == 1) ShowSelected(repeated);
    }

    private static void ColorLevel(DataGridViewRow row, string column, string value) =>
        row.Cells[column].Style.ForeColor = value == "오류" ? Color.Firebrick : value == "경고" ? Color.DarkGoldenrod : Color.DimGray;

    private void ShowSelected(DataGridView table)
    {
        if (table.CurrentRow?.Tag is not IncidentAnalysisService.Incident e) return;
        detail.Text = $"{At(e)} | {e.Category} | {e.Level} | {e.Code}\r\n{e.Path}\r\n\r\n{e.Message}\r\n\r\n관측 로그입니다. 반복 수는 동일 메시지 행 수이며 독립 장애 횟수 또는 원인 확정을 뜻하지 않습니다.";
    }

    private void OpenSelected()
    {
        if (tabs.SelectedIndex == 2) return;
        var table = tabs.SelectedIndex == 1 ? repeated : events;
        if (table.CurrentRow?.Tag is not IncidentAnalysisService.Incident e || !File.Exists(e.Path)) return;
        try { var info = new ProcessStartInfo("notepad.exe") { UseShellExecute = false }; info.ArgumentList.Add(e.Path); Process.Start(info); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "로그 열기 실패"); }
    }

    private void Export()
    {
        if (snapshot == null || filtered.Length == 0) return;
        if (MessageBox.Show(this, "검색 결과에 로그 메시지와 로컬 경로가 포함됩니다. 기본 비밀값 가림만 적용되므로 공유 전 내용을 검토하세요.", "결과 저장", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        using var picker = new SaveFileDialog { Filter = "JSON|*.json", FileName = "IntegratedIncidentReport.json" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(picker.FileName, JsonSerializer.Serialize(new { CreatedUtc = DateTime.UtcNow, snapshot.FilesRead, snapshot.FilesSkipped, snapshot.Notes, Incidents = filtered }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "저장 실패"); }
    }
}
