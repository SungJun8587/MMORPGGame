using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class ToolHome : Form
{
    readonly TextBox data = new() { Dock = DockStyle.Fill };
    readonly ListBox maps = new() { Dock = DockStyle.Fill };
    readonly TextBox search = new() { Dock = DockStyle.Fill, PlaceholderText = "맵 이름 검색..." };
    readonly List<string> allMaps = new();
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 32 };
    readonly Label details = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    readonly Label summary = new() { Dock = DockStyle.Fill };
    static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "LastGameData.txt");
    void RememberRoot(string root)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            string temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, root); File.Move(temp, SettingsPath, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) { Console.Error.WriteLine("Settings: " + ex.Message); }
    }
    Process? child;
    string? loadedRoot;
    public ToolHome()
    {
        Text = "GameTool | MMORPG Studio"; Width = 1280; Height = 800;
        MinimumSize = new Size(950, 600); AutoScaleMode = AutoScaleMode.Dpi; StartPosition = FormStartPosition.CenterScreen;
        var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 270));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        bar.Controls.Add(new Label { Text = "MMORPG STUDIO", Width = 190, Height = 42,
            Font = new Font(Font.FontFamily, 12, FontStyle.Bold) });
        void Add(string title, Action action)
        {
            var button = new Button { Text = title, Width = 220, Height = 36, TextAlign = ContentAlignment.MiddleLeft };
            button.Click += (_, _) => { try { if (title != "GameData 선택" && title != "새로 고침" && title != "UI 편집" && title != "기능창 편집" && title != "GPU Water 시각 검토" && title != "패치 내보내기" && loadedRoot == null) throw new InvalidOperationException("GameData 경로를 먼저 적용하세요."); action(); } catch(Exception ex) { status.Text = ex.Message; MessageBox.Show(this, ex.Message, "GameTool", MessageBoxButtons.OK, MessageBoxIcon.Error); } };
            bar.Controls.Add(button);
        }
        void Group(string title)
        {
            bar.Controls.Add(new Label { Text = title, Width = 210, Height = 30,
                Margin = new Padding(3, 12, 3, 0), ForeColor = StudioTheme.Accent,
                Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.BottomLeft });
        }
        Group("프로젝트");
        Add("GameData 선택", () => { using var d = new FolderBrowserDialog(); if(d.ShowDialog(this)==DialogResult.OK) { data.Text=d.SelectedPath; RefreshMaps(); } });
        Add("새로 고침", RefreshMaps);
        Group("월드 제작");
        Add("월드 탐색",()=>Launch(true));
        Add("맵 편집",()=>Launch(false));
        Add("월드 데이터", () => { try { using var editor = new WorldDataEditor(data.Text, SelectedMap()); editor.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("경관 편집", () => { using var editor = new LandscapeEditor(data.Text); editor.ShowDialog(this); });
        Add("Zone1 돌길 편집", () => { try { using var dialog = new RoadDesignDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this, ex.Message); } });
        Group("UI 제작");
        Add("UI 편집", () => { using var editor = new LayoutEditor(); editor.ShowDialog(this); });
        Add("기능창 편집", () => { using var editor = new WindowLayoutEditor(); editor.ShowDialog(this); });
        Group("리소스 관리");
        Add("Asset Manager", () => { try { using var dialog = new AssetManagerDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("리소스 검사", () => { using var editor = new AssetInspector(data.Text); editor.ShowDialog(this); });
        Add("이미지 인벤토리", () => { try { using var dialog = new ImageInventoryDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("Asset Audit Dashboard", () => { try { using var dialog = new AssetAuditDashboard(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Group("검증 및 안전");
        Add("충돌 / 이동 영역 검토", () => { if(maps.SelectedItem is string file) { using var dialog = new NavigationReviewDialog(data.Text, file); dialog.ShowDialog(this); } });
        Add("경로 미리보기", () => { using var d = new RoutePreviewDialog(data.Text, SelectedMap()); d.ShowDialog(this); });
        Add("월드 데이터 검증", () => { using var d = new WorldAuditDialog(data.Text); d.ShowDialog(this); });
        Add("맵 파이프라인 / 안전 관리", () => { try { using var dialog = new MapPipelineDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("GPU Water 시각 검토", () => { using var dialog = new WaterAlphaReviewDialog(); dialog.ShowDialog(this); });
        Add("경관 백업 / 배포 검증", () => { using var d = new LandscapeReleaseDialog(data.Text); d.ShowDialog(this); });
        Group("빌드 및 배포");
        Add("패치 내보내기", () => { using var d = new PatchExportDialog(); d.ShowDialog(this); });
        Add("뷰어 실행", () => { using var d = new ViewerLaunchDialog(data.Text, maps.SelectedItem as string); d.ShowDialog(this); });
        Add("Release 빌드 관리", () => { using var dialog = new ReleaseBuildDialog(data.Text); dialog.ShowDialog(this); });
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(16) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        content.Controls.Add(new Label { Text = "World Workspace", Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 18, FontStyle.Bold) }, 0, 0);
        content.Controls.Add(data, 0, 1);
        content.Controls.Add(new Label { Text = "맵 목록 — 더블 클릭하여 월드 탐색", Dock = DockStyle.Fill }, 0, 2);
        maps.DoubleClick += (_, _) => Launch(true);
        content.Controls.Add(search, 0, 3);
        content.Controls.Add(summary, 0, 4);
        content.Controls.Add(maps, 0, 5);
        content.Controls.Add(details, 0, 6);
        maps.SelectedIndexChanged += (_, _) => UpdateDetails();
        data.TextChanged += (_, _) => { if (loadedRoot != null && !string.Equals(data.Text.Trim(), loadedRoot, StringComparison.OrdinalIgnoreCase)) { loadedRoot = null; allMaps.Clear(); FilterMaps(); status.Text = "경로 변경됨 — Enter 또는 F5로 적용하세요."; } };
        maps.Format += (_, e) => { if(e.ListItem is string path) e.Value = Path.GetFileName(path); };
        maps.FormattingEnabled = true;
        search.TextChanged += (_, _) => FilterMaps();
        data.KeyDown += (_, e) => { if(e.KeyCode == Keys.Enter) { RefreshMaps(); e.SuppressKeyPress = true; } };
        KeyPreview = true;
        KeyDown += (_, e) => { if(e.KeyCode == Keys.F5) { RefreshMaps(); e.Handled = true; } else if(e.Control && e.KeyCode == Keys.F) { search.Focus(); e.SuppressKeyPress = true; } };
        workspace.Controls.Add(bar, 0, 0);
        workspace.Controls.Add(content, 1, 0);
        Controls.Add(workspace);
        Controls.Add(status);
        StudioTheme.Apply(this);
        try { if (File.Exists(SettingsPath)) { string saved = File.ReadAllText(SettingsPath).Trim(); if (Directory.Exists(Path.Combine(saved, "Maps"))) data.Text = saved; } }
        catch (Exception ex) { Console.Error.WriteLine("Settings: " + ex.Message); }
        for(DirectoryInfo? d=new DirectoryInfo(AppContext.BaseDirectory);d!=null && string.IsNullOrWhiteSpace(data.Text);d=d.Parent) { var candidate=Path.Combine(d.FullName,"GameData"); if(Directory.Exists(Path.Combine(candidate,"Maps"))) { data.Text=candidate; break; } }
        RefreshMaps();
    }
    string SelectedMap() => maps.SelectedItem as string ?? throw new InvalidOperationException("먼저 맵을 선택하세요.");
    void RefreshMaps()
    {
        allMaps.Clear();
        loadedRoot = null;
        try
        {
            var root = data.Text.Trim();
            if (string.IsNullOrWhiteSpace(root)) { FilterMaps(); status.Text = "GameData 폴더를 선택하세요."; return; }
            var dir = Path.Combine(root, "Maps");
            if (!Directory.Exists(dir)) { FilterMaps(); status.Text = "GameData 폴더를 선택하세요."; return; }
            root = Path.GetFullPath(root);
            dir = Path.Combine(root, "Maps");
            allMaps.AddRange(Directory.EnumerateFiles(dir, "*.map.json").Where(p => !p.EndsWith(".tmp.map.json", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFullPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            data.Text = root;
            loadedRoot = root;
            RememberRoot(root);
            FilterMaps();
        }
        catch(Exception ex) { allMaps.Clear(); FilterMaps(); status.Text = ex.Message; }
    }
    void FilterMaps()
    {
        var previous = maps.SelectedItem as string;
        maps.BeginUpdate();
        try
        {
            maps.Items.Clear();
            foreach(var path in allMaps)
                if(Path.GetFileName(path).Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)) maps.Items.Add(path);
            if(previous != null && maps.Items.Contains(previous)) maps.SelectedItem = previous;
            else if(maps.Items.Count > 0) maps.SelectedIndex = 0;
        }
        finally { maps.EndUpdate(); }
        UpdateDetails();
        status.Text = $"맵 {maps.Items.Count}/{allMaps.Count}개 | F5 새로 고침 · Ctrl+F 검색";
    }
    void UpdateDetails()
    {
        summary.Text = $"WORLD LIBRARY     전체 {allMaps.Count}개     검색 결과 {maps.Items.Count}개";
        if (maps.SelectedItem is not string path) { details.Text = "선택한 맵 없음"; return; }
        try
        {
            var file = new FileInfo(path);
            var layout = path.Substring(0, path.Length - ".map.json".Length) + ".layout.json";
            details.Text = $"선택한 맵: {file.Name}\r\n파일 크기: {file.Length:N0} bytes   |   수정: {file.LastWriteTime:yyyy-MM-dd HH:mm}\r\n레이아웃 파일: {(File.Exists(layout) ? "있음" : "없음")}\r\n{file.FullName}";
        }
        catch (Exception ex) { details.Text = "맵 정보 확인 실패: " + ex.Message; }
    }
    void Launch(bool explore)
    {
        if(maps.SelectedItem is not string file) return;
        try {
            if(child!=null && !child.HasExited) { status.Text="기존 편집기를 먼저 닫으세요."; return; }
            child?.Dispose(); child=null;
            var exe=Environment.ProcessPath ?? throw new InvalidOperationException("Executable not found");
            var info=new ProcessStartInfo(exe) { UseShellExecute=false };
            if(Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(ToolHome).Assembly.Location);
            if(explore) info.ArgumentList.Add("--explore"); info.ArgumentList.Add(file); info.ArgumentList.Add(Path.GetFullPath(data.Text));
            child=Process.Start(info); status.Text="편집기 실행: "+Path.GetFileName(file);
        } catch(Exception ex) { status.Text=ex.Message; Game.MapEditor.ErrorLog.Write(ex); }
    }
    protected override void Dispose(bool disposing) { if(disposing) child?.Dispose(); base.Dispose(disposing); }
}
