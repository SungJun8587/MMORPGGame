using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Windows.Forms;
using GameTool.App;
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
        // Keep the title and search box fixed; only tool entries are scrollable.
        var navigation = new Panel { Dock = DockStyle.Fill };
        var menuHeader = new Panel { Dock = DockStyle.Top, Height = 92, Padding = new Padding(12, 8, 12, 4) };
        var menuTitle = new Label { Text = "MMORPG STUDIO", Dock = DockStyle.Top, Height = 42,
            Font = new Font(Font.FontFamily, 12, FontStyle.Bold) };
        // GT18: filter tool buttons without changing their actions or GameData requirements.
        var menuSearch = new TextBox { Dock = DockStyle.Top, PlaceholderText = "도구 검색 (Ctrl+K)" };
        menuHeader.Controls.Add(menuSearch);
        menuHeader.Controls.Add(menuTitle);
        var bar = new StableMenuFlowPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(12, 4, 12, 12) };
        navigation.Controls.Add(bar);
        navigation.Controls.Add(menuHeader);
        var menuEntries = new List<(Control Control, bool IsHeading)>();
        var menuGroups = new List<(Label Heading, List<Button> Buttons)>();
        List<Button>? currentGroup = null;
        void FilterMenu()
        {
            string query = menuSearch.Text.Trim();
            int scrollY = -bar.AutoScrollPosition.Y;
            bar.SuspendLayout();
            try
            {
                foreach (var group in menuGroups)
                {
                    bool groupMatches = group.Heading.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
                    bool anyVisible = false;
                    foreach (var button in group.Buttons)
                    {
                        bool visible = query.Length == 0 || groupMatches || button.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
                        button.Visible = visible;
                        anyVisible |= visible;
                    }
                    group.Heading.Visible = anyVisible;
                }
                // Standalone entries, if introduced later, remain searchable.
                foreach (var entry in menuEntries)
                    if (!entry.IsHeading && !menuGroups.Any(g => g.Buttons.Contains(entry.Control)))
                        entry.Control.Visible = query.Length == 0 || entry.Control.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                bar.ResumeLayout(true);
                // Filtering changes the scroll extent; restore within the new valid range.
                bar.AutoScrollPosition = new Point(0, scrollY);
            }
        }
        menuSearch.TextChanged += (_, _) => FilterMenu();
        menuSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                menuSearch.Clear();
                e.SuppressKeyPress = true;
            }
        };
        void Add(string title, Action action, bool requiresGameData = true)
        {
            var button = new Button { Text = title, Width = 220, Height = 36, TextAlign = ContentAlignment.MiddleLeft };
            button.Click += (_, _) => { try { if (requiresGameData && loadedRoot == null) throw new InvalidOperationException("GameData 경로를 먼저 적용하세요."); action(); } catch(Exception ex) { status.Text = ex.Message; MessageBox.Show(this, ex.Message, "GameTool", MessageBoxButtons.OK, MessageBoxIcon.Error); } };
            bar.Controls.Add(button);
            menuEntries.Add((button, false));
            currentGroup?.Add(button);
        }
        void Group(string title)
        {
            var heading = new Label { Text = title, Width = 210, Height = 30,
                Margin = new Padding(3, 12, 3, 0), ForeColor = StudioTheme.Accent,
                Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.BottomLeft };
            bar.Controls.Add(heading);
            menuEntries.Add((heading, true));
            currentGroup = new List<Button>();
            menuGroups.Add((heading, currentGroup));
        }
        Group("프로젝트");
        Add("프로젝트 상태 점검", () => { using var dialog = new ProjectHealthDialog(FindRepositoryRoot(), loadedRoot); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("통합 개발 대시보드 / 원클릭 검증", () => { using var dialog = new DevelopmentDashboardDialog(FindRepositoryRoot(), loadedRoot); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("GameData 선택", () => { using var d = new FolderBrowserDialog(); if(d.ShowDialog(this)==DialogResult.OK) { data.Text=d.SelectedPath; RefreshMaps(); } }, requiresGameData: false);
        Add("새로 고침", RefreshMaps, requiresGameData: false);
        Group("월드 제작");
        Add("월드 탐색",()=>Launch(true));
        Add("맵 편집",()=>Launch(false));
        Add("월드 데이터", () => { try { using var editor = new WorldDataEditor(data.Text, SelectedMap()); editor.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("경관 편집", () => { using var editor = new LandscapeEditor(data.Text); editor.ShowDialog(this); });
        Add("청크·LOD·도로 통합 관리", () => { using var dialog = new WorldChunkDashboardDialog(data.Text); dialog.ShowDialog(this); });
        Add("Zone1 돌길 편집", () => { try { using var dialog = new RoadDesignDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this, ex.Message); } });
        Group("UI 제작");
        Add("UI 편집", () => { using var editor = new LayoutEditor(); editor.ShowDialog(this); }, requiresGameData: false);
        Add("기능창 편집", () => { using var editor = new WindowLayoutEditor(); editor.ShowDialog(this); }, requiresGameData: false);
        Group("리소스 관리");
        Add("아틀라스 자동 제작", () => { using var dialog = new AtlasStudioDialog(data.Text); dialog.ShowDialog(this); });
        Add("Asset Manager", () => { try { using var dialog = new AssetManagerDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("리소스 검사", () => { using var editor = new AssetInspector(data.Text); editor.ShowDialog(this); });
        Add("이미지 인벤토리", () => { try { using var dialog = new ImageInventoryDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("Asset Audit Dashboard", () => { try { using var dialog = new AssetAuditDashboard(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("리소스 안전 정리", () => { using var dialog = new ResourceCleanupDialog(data.Text); dialog.ShowDialog(this); });
        Add("스크립트 중복·참조 검사", () => { using var dialog = new ScriptAuditDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("맵·아틀라스 정리 검사", () => { using var dialog = new ScriptOperationsDialog(FindRepositoryRoot(), false); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("검증 및 안전");
        Add("충돌 / 이동 영역 검토", () => { if(maps.SelectedItem is string file) { using var dialog = new NavigationReviewDialog(data.Text, file); dialog.ShowDialog(this); } });
        Add("경로 미리보기", () => { using var d = new RoutePreviewDialog(data.Text, SelectedMap()); d.ShowDialog(this); });
        Add("월드 데이터 검증", () => { using var d = new WorldAuditDialog(data.Text); d.ShowDialog(this); });
        Add("GameData 정합성 / 안전 백업", () => { using var d = new GameDataSafetyDialog(data.Text); d.ShowDialog(this); });
        Add("클라이언트 데이터 비교", () => { using var d = new ClientDataAuditDialog(data.Text); d.ShowDialog(this); });
        Add("맵 파이프라인 / 안전 관리", () => { try { using var dialog = new MapPipelineDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("GPU Water 시각 검토", () => { using var dialog = new WaterAlphaReviewDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("경관 백업 / 배포 검증", () => { using var d = new LandscapeReleaseDialog(data.Text); d.ShowDialog(this); });
        Add("Tools 의존성 검사", () => { using var dialog = new ToolDependencyAuditDialog(data.Text); dialog.ShowDialog(this); });
        Add("통합 환경 진단", () => { using var dialog = new IntegrationHealthDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("작업 기록");
        Add("실행 로그 대시보드", () => { using var dialog = new ExecutionLogDashboardDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("성능 분석");
        Add("GameViewer 빌드 성능 측정", () => { using var dialog = new BuildPerformanceDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("빌드 회귀 검증", () => { using var dialog = new BuildVerificationDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("GameViewer 빌드/게시", () => { using var dialog = new ViewerBuildDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("정식 배포 관리자", () => { using var dialog = new OfficialPublishDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("클라이언트 프레임 분석", () => { using var dialog = new ClientFrameAnalysisDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("서버 관리");
        Add("서버 관리 대시보드", () => { using var d = new ServerManagerDialog(data.Text); d.ShowDialog(this); });
        Add("계정 서버 스택 시작", () => { using var dialog = new AccountStackStartDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("로컬 게임 프로세스 종료", () => { using var dialog = new LocalProcessStopDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("전체 서버 배포", () => { using var dialog = new ScriptOperationsDialog(FindRepositoryRoot(), true); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("GameTool 운영 통합 검사", () => { using var dialog = new GameToolOperationsAuditDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("빌드 및 배포");
        Add("GameViewer 런처 패키지 배포", () => { using var dialog = new LauncherPublishDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("패치 내보내기", () => { using var d = new PatchExportDialog(); d.ShowDialog(this); }, requiresGameData: false);
        Add("뷰어 실행", () => { using var d = new ViewerLaunchDialog(data.Text, maps.SelectedItem as string); d.ShowDialog(this); });
        Add("Release 빌드 관리", () => { using var dialog = new ReleaseBuildDialog(data.Text); dialog.ShowDialog(this); });
        Add("배포 패키지 검증", () => { using var dialog = new DeploymentPackageDialog(data.Text); dialog.ShowDialog(this); });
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
        KeyDown += (_, e) => { if (e.Control && e.KeyCode == Keys.K) { menuSearch.Focus(); menuSearch.SelectAll(); e.SuppressKeyPress = true; } else if(e.KeyCode == Keys.F5) { RefreshMaps(); e.Handled = true; } else if(e.Control && e.KeyCode == Keys.F) { search.Focus(); e.SuppressKeyPress = true; } };
        workspace.Controls.Add(navigation, 0, 0);
        workspace.Controls.Add(content, 1, 0);
        Controls.Add(workspace);
        Controls.Add(status);
        StudioTheme.Apply(this);
        try { if (File.Exists(SettingsPath)) { string saved = File.ReadAllText(SettingsPath).Trim(); if (Directory.Exists(Path.Combine(saved, "Maps"))) data.Text = saved; } }
        catch (Exception ex) { Console.Error.WriteLine("Settings: " + ex.Message); }
        for(DirectoryInfo? d=new DirectoryInfo(AppContext.BaseDirectory);d!=null && string.IsNullOrWhiteSpace(data.Text);d=d.Parent) { var candidate=Path.Combine(d.FullName,"GameData"); if(Directory.Exists(Path.Combine(candidate,"Maps"))) { data.Text=candidate; break; } }
        RefreshMaps();
    }
    private string FindRepositoryRoot()
    {
        // The audit script expects the repository root, not the GameData folder.
        if (!string.IsNullOrWhiteSpace(data.Text))
        {
            try
            {
                var gameData = new DirectoryInfo(Path.GetFullPath(data.Text.Trim()));
                if (gameData.Name.Equals("GameData", StringComparison.OrdinalIgnoreCase) && gameData.Parent != null)
                {
                    string candidate = gameData.Parent.FullName;
                    if (File.Exists(Path.Combine(candidate, "GameTool", "GameTool.csproj"))) return candidate;
                }
            }
            catch (Exception) { /* Fall back to executable ancestry. */ }
        }
        for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "GameTool", "GameTool.csproj"))) return directory.FullName;
        throw new DirectoryNotFoundException("저장소 루트를 찾지 못했습니다. GameTool/GameTool.csproj 경로를 확인하세요.");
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

// Suppress focus-driven automatic scroll jumps in the navigation list.
// Wheel and scrollbar scrolling remain available.
internal sealed class StableMenuFlowPanel : FlowLayoutPanel
{
    protected override Point ScrollToControl(Control activeControl) => DisplayRectangle.Location;
}
