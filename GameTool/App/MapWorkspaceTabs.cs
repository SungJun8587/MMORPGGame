using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only map document tabs. Editors remain separate to preserve their existing behavior.</summary>
internal sealed class MapWorkspaceTabs : TabControl
{
    private readonly Dictionary<string, TabPage> opened = new(StringComparer.OrdinalIgnoreCase);
    private TabPage? library;
    private readonly Action<string, string>? openEditor;
    private readonly Dictionary<TabPage, TextBox> documentDetails = new();
    private bool closingDocuments;

    public MapWorkspaceTabs(Action<string, string>? openEditor = null)
    {
        this.openEditor = openEditor;
        InitializeTabs();
    }

    private void InitializeTabs()
    {
        Dock = DockStyle.Fill;
        Padding = new Point(14, 6);
        HotTrack = true;
        ShowToolTips = true;
        ContextMenuStrip = new ContextMenuStrip();
        ContextMenuStrip.Items.Add("현재 정보 탭 닫기 (Ctrl+W)", null, (_, _) => CloseActiveDocument());
        ContextMenuStrip.Items.Add("모든 정보 탭 닫기", null, (_, _) => CloseAllDocuments());
        ContextMenuStrip.Opening += (_, _) =>
        {
            ContextMenuStrip.Items[0].Enabled = SelectedTab != null && SelectedTab != library;
            ContextMenuStrip.Items[1].Enabled = opened.Count > 0;
        };
    }

    public void AddLibrary(Control content)
    {
        if (library != null) throw new InvalidOperationException("Library tab already exists.");
        library = new TabPage("월드 라이브러리") { ToolTipText = "맵 목록과 GameData 관리" };
        library.Controls.Add(content);
        TabPages.Add(library);
    }

    public void OpenMap(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Map path is required.", nameof(path));
        path = Path.GetFullPath(path);
        if (opened.TryGetValue(path, out var existing))
        {
            RefreshDocument(existing, path);
            SelectedTab = existing;
            return;
        }
        var tab = new TabPage(Path.GetFileName(path)) { ToolTipText = path, Tag = path };
        var details = new TextBox
        {
            Name = "DocumentDetails", Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            Font = new Font("Consolas", 10f), Margin = new Padding(12)
        };
        // A lightweight document workspace: keep OpenTK editors in their proven
        // windows rather than reparenting their GL contexts into WinForms tabs.
        var inspector = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12), AutoScroll = true };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 132,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        var heading = new Label { Text = "맵 작업", Dock = DockStyle.Top, Height = 32,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        foreach (var entry in new[] { ("맵 편집", "맵 편집"), ("월드 탐색", "월드 탐색"), ("월드 데이터", "월드 데이터") })
        {
            var button = new Button { Text = entry.Item1, Width = 155, Height = 32,
                AccessibleName = entry.Item1 + " 열기" };
            string command = entry.Item2;
            button.Click += (_, _) => openEditor?.Invoke(command, path);
            actions.Controls.Add(button);
        }
        var metadata = new Label
        {
            Name = "MapMetadata", Dock = DockStyle.Top, Height = 100,
            AutoEllipsis = true, AccessibleName = "선택한 맵 파일 상태"
        };
        inspector.Controls.Add(actions);
        inspector.Controls.Add(metadata);
        inspector.Controls.Add(heading);
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        split.Controls.Add(details, 0, 0);
        split.Controls.Add(inspector, 1, 0);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 43, Padding = new Padding(8, 5, 8, 4) };
        var refresh = new Button { Text = "새로 고침", AutoSize = true };
        refresh.Click += (_, _) => RefreshDocument(tab, path);
        var close = new Button { Text = "탭 닫기", AutoSize = true };
        close.Click += (_, _) => CloseDocument(tab);
        toolbar.Controls.Add(refresh);
        toolbar.Controls.Add(close);
        tab.Controls.Add(split);
        tab.Controls.Add(toolbar);
        TabPages.Add(tab);
        opened.Add(path, tab);
        documentDetails.Add(tab, details);
        RefreshDocument(tab, path);
        SelectedTab = tab;
        StudioTheme.Apply(tab);
    }

    private void RefreshDocument(TabPage tab, string path)
    {
        // The details TextBox is nested inside a TableLayoutPanel. Keep a direct
        // reference rather than looking only at the TabPage's immediate children.
        if (!documentDetails.TryGetValue(tab, out var details) || details.IsDisposed) return;
        var metadata = FindControl(tab, "MapMetadata") as Label;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                details.Text = "파일을 찾을 수 없습니다.\r\n" + path;
                if (metadata != null) metadata.Text = "상태: 파일 없음";
                return;
            }
            string layout = path.EndsWith(".map.json", StringComparison.OrdinalIgnoreCase)
                ? path[..^".map.json".Length] + ".layout.json" : "";
            bool hasLayout = layout.Length != 0 && File.Exists(layout);
            details.Text = $"맵 문서 정보 (읽기 전용)\r\n\r\n파일명: {file.Name}\r\n" +
                $"경로: {file.FullName}\r\n크기: {file.Length:N0} bytes\r\n" +
                $"수정 시각: {file.LastWriteTime:yyyy-MM-dd HH:mm:ss}\r\n" +
                $"레이아웃: {(layout.Length == 0 ? "해당 없음" : hasLayout ? "존재" : "없음")}\r\n\r\n" +
                "실제 맵 편집은 오른쪽 '맵 편집' 또는 '월드 탐색'을 사용하세요.";
            if (metadata != null)
                metadata.Text = $"파일 상태: 정상\r\n크기: {file.Length:N0} bytes\r\n" +
                    $"마지막 수정: {file.LastWriteTime:yyyy-MM-dd HH:mm}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            details.Text = "맵 정보 로드 실패: " + ex.Message;
            if (metadata != null) metadata.Text = "상태: 정보 조회 실패";
        }
    }

    private static Control? FindControl(Control root, string name)
    {
        if (root.Name == name) return root;
        foreach (Control child in root.Controls)
        {
            var found = FindControl(child, name);
            if (found != null) return found;
        }
        return null;
    }

    public bool CloseActiveDocument() => SelectedTab != null && CloseDocument(SelectedTab);

    private bool CloseDocument(TabPage tab)
    {
        if (tab == library || tab.IsDisposed || !TabPages.Contains(tab)) return false;
        if (tab.Tag is string path) opened.Remove(path);
        documentDetails.Remove(tab);
        TabPages.Remove(tab);
        tab.Dispose();
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            opened.Clear();
            documentDetails.Clear();
            library = null;
        }
        base.Dispose(disposing);
    }

    private void CloseAllDocuments()
    {
        if (closingDocuments) return;
        closingDocuments = true;
        try
        {
            foreach (var tab in new List<TabPage>(opened.Values)) CloseDocument(tab);
            if (library != null && !library.IsDisposed && TabPages.Contains(library)) SelectedTab = library;
        }
        finally { closingDocuments = false; }
    }
}
