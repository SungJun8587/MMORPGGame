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
    // Pinned tools are stored independently of GameData and survive restarts.
    static string FavoritesPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "PinnedTools.txt");
    readonly HashSet<string> pinnedTools = new(StringComparer.Ordinal);
    static string WorkspacePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "WorkspaceLayout.txt");
    static string RecentToolsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "RecentTools.txt");
    readonly List<string> recentTools = new();
    Process? child;
    string? loadedRoot;
    public ToolHome()
    {
        Text = "GameTool | MMORPG Studio"; Width = 1280; Height = 800;
        MinimumSize = new Size(950, 600); AutoScaleMode = AutoScaleMode.Dpi; StartPosition = FormStartPosition.CenterScreen;
        // Resizable navigation/workspace split; persist user layout across sessions.
        var workspace = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.None, SplitterWidth = 6 };
        int desiredNavigationWidth = 270;
        try
        {
            if (File.Exists(WorkspacePath) && int.TryParse(File.ReadAllText(WorkspacePath).Trim(), out int savedWidth))
                desiredNavigationWidth = Math.Clamp(savedWidth, 210, 520);
        }
        catch (Exception ex) { Console.Error.WriteLine("Workspace layout: " + ex.Message); }
        Shown += (_, _) =>
        {
            // SplitContainer validates minimum sizes immediately. During construction
            // its width can still be too small, so configure the split after layout.
            const int navigationMinimum = 210;
            const int documentMinimum = 400;
            int available = workspace.ClientSize.Width - workspace.SplitterWidth;
            if (available < navigationMinimum + documentMinimum) return;

            // Move the divider while the default minimum sizes are still in effect.
            // Then establish the final limits, avoiding an exception from either setter.
            int desired = Math.Clamp(desiredNavigationWidth,
                navigationMinimum, available - documentMinimum);
            workspace.SplitterDistance = desired;
            workspace.Panel1MinSize = navigationMinimum;
            workspace.Panel2MinSize = documentMinimum;
        };
        FormClosing += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(WorkspacePath)!);
                string temporary = WorkspacePath + ".tmp";
                File.WriteAllText(temporary, workspace.SplitterDistance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(temporary, WorkspacePath, true);
            }
            catch (Exception ex) { Console.Error.WriteLine("Workspace layout: " + ex.Message); }
        };
        // Keep the title and search box fixed; only tool entries are scrollable.
        var navigation = new Panel { Dock = DockStyle.Fill };
        var menuHeader = new Panel { Dock = DockStyle.Top, Height = 92, Padding = new Padding(12, 8, 12, 4) };
        var menuTitle = new Label { Text = "MMORPG STUDIO", Dock = DockStyle.Top, Height = 42,
            Font = new Font(Font.FontFamily, 12, FontStyle.Bold) };
        // GT18: filter tool buttons without changing their actions or GameData requirements.
        var menuSearch = new TextBox { Dock = DockStyle.Top, PlaceholderText = "도구 검색 (Ctrl+K)", AccessibleDescription = "이름으로 도구 목록을 필터링" };
        menuHeader.Controls.Add(menuSearch);
        menuHeader.Controls.Add(menuTitle);
        var bar = new StableMenuFlowPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(12, 4, 12, 12) };
        navigation.Controls.Add(bar);
        navigation.Controls.Add(menuHeader);
        var quickAccess = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 0, AutoScroll = true,
            WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(4, 2, 4, 2) };
        var toolActions = new Dictionary<string, Action>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(RecentToolsPath))
                recentTools.AddRange(File.ReadAllLines(RecentToolsPath).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Take(12));
        }
        catch (Exception ex) { Console.Error.WriteLine("Recent tools: " + ex.Message); }
        var toolRequirements = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FavoritesPath))
                foreach (var name in File.ReadAllLines(FavoritesPath))
                    if (!string.IsNullOrWhiteSpace(name)) pinnedTools.Add(name.Trim());
        }
        catch (Exception ex) { Console.Error.WriteLine("Pinned tools: " + ex.Message); }
        string NormalizeBuildMenu(string name) => name switch
        {
            "통합 빌드 관리" or "서버 빌드" or "클라이언트 빌드" or "GameTool 빌드" or "XlsxConverter 빌드" or "클라이언트 빌드 성능 측정" => "통합 빌드",
            "Asset Manager" or "리소스 안전 정리" or "리소스 검사" or "이미지 인벤토리" or "Asset Audit Dashboard" => "리소스 통합 검사",
            "GameTool 운영 통합 검사" => "통합 진단 센터",
            _ => name
        };
        var normalizedRecent = recentTools.Select(NormalizeBuildMenu).Distinct(StringComparer.Ordinal).ToArray();
        recentTools.Clear();
        recentTools.AddRange(normalizedRecent);
        var normalizedPins = pinnedTools.Select(NormalizeBuildMenu).Distinct(StringComparer.Ordinal).ToArray();
        pinnedTools.Clear();
        foreach (var name in normalizedPins) pinnedTools.Add(name);
        void RunTool(string title)
        {
            try
            {
                if (toolRequirements[title] && loadedRoot == null)
                    throw new InvalidOperationException("GameData 경로를 먼저 적용하세요.");
                toolActions[title]();
                recentTools.Remove(title);
                recentTools.Insert(0, title);
                if (recentTools.Count > 12) recentTools.RemoveRange(12, recentTools.Count - 12);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(RecentToolsPath)!);
                    string temp = RecentToolsPath + ".tmp";
                    File.WriteAllLines(temp, recentTools);
                    File.Move(temp, RecentToolsPath, true);
                }
                catch (Exception ex) { Console.Error.WriteLine("Recent tools: " + ex.Message); }
                status.Text = "실행한 도구: " + title;
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
                MessageBox.Show(this, ex.Message, "GameTool", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        void SavePins()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FavoritesPath)!);
                string temporary = FavoritesPath + ".tmp";
                File.WriteAllLines(temporary, pinnedTools.OrderBy(x => x, StringComparer.Ordinal));
                File.Move(temporary, FavoritesPath, true);
            }
            catch (Exception ex) { status.Text = "즐겨찾기 저장 실패: " + ex.Message; }
        }
        void RefreshPins()
        {
            quickAccess.SuspendLayout();
            try
            {
                foreach (var old in quickAccess.Controls.Cast<Control>().ToArray())
                {
                    var context = old.ContextMenuStrip;
                    old.Dispose();
                    context?.Dispose();
                }
                quickAccess.Controls.Clear();
                foreach (string title in pinnedTools.OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (!toolActions.ContainsKey(title)) continue;
                    var pinned = new Button { Text = "★ " + title, AutoSize = true, Height = 29,
                        AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(3) };
                    pinned.Click += (_, _) => RunTool(title);
                    pinned.ContextMenuStrip = new ContextMenuStrip();
                    pinned.ContextMenuStrip.Items.Add("즐겨찾기 해제", null, (_, _) =>
                    { pinnedTools.Remove(title); SavePins(); RefreshPins(); });
                    quickAccess.Controls.Add(pinned);
                }
                quickAccess.Height = quickAccess.Controls.Count == 0 ? 0 : 43;
            }
            finally { quickAccess.ResumeLayout(true); }
        }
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
        var menuHelp = new ToolTip { AutoPopDelay = 12000, InitialDelay = 350, ReshowDelay = 150, ShowAlways = true };
        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["스크립트 중복·참조 검사"] = "GameTool Scripts의 중복 파일과 참조 경로를 검사",
            ["맵·리소스 정리 검사"] = "맵과 클라이언트 리소스 정리 관련 자동화 검사",
            ["GameTool 운영 진단"] = "GameTool 운영 스크립트 및 실행 환경 진단",
            ["뷰어 실행"] = "GameViewer 클라이언트 실행 및 테스트",
            ["클라이언트 설정 관리"] = "GameViewer.json, EngineSettings.json 및 UserSettings.json 기본 설정 생성·편집·검증·백업",
            ["UI 편집"] = "GameViewer HUD 레이아웃 편집",
            ["LogServer 운영 관리"] = "그룹별 실행 계획, 안전한 시작·종료, 수집 모니터링 및 LogDB 상태 조회",
            ["게임 경제 통계 대시보드"] = "그룹별 재화·아이템 변동, 콘텐츠 사유, 캐릭터 및 거래 검토 후보",
            ["게임 이벤트 · 경제 거래 조회"] = "그룹별 LogDB · 재화/아이템 · 거래 ID 및 콘텐츠 사유 추적",
            ["통합 로그 관리"] = "JSON 로그 설정 · 경로 검사 · 조회 · 과거 로그 격리",
            ["통합 오류 분석"] = "서버·클라이언트·GameTool 로그 및 장애 보고서 분석",
            ["작업 자동화 / 예약"] = "읽기 전용 검사 구성·순서·예약·이력",
            ["리소스 통합 검사"] = "정적 리소스 경로·후보 참조 및 기존 매니페스트 검증",
            ["MySQL · Redis 관리 센터"] = "읽기 전용 데이터베이스 연결 및 상태 조회",
            ["Redis 서버 생존 모니터"] = "설정 기반 Redis Heartbeat TTL 및 상태 변화 조회",
            ["통합 테스트 센터"] = "GameTest 검색, 선택 실행 및 결과 이력",
            ["GameData 통합 검사"] = "JSON·참조·월드·Excel 검사 및 안전 백업",
            ["통합 빌드"] = "전체·선택 프로젝트 빌드, 결과 및 성능 측정",
            ["빌드 회귀 검증"] = "빌드 결과의 회귀 여부 검증",
            ["실행 로그 대시보드"] = "작업 실행 로그와 오류 이력 조회",
            ["로컬 서버 관리"] = "로컬 서버 상태, 순차 시작, 안전 종료 및 강제 종료 관리",
            ["원격 서버 관리 (ServerFleet)"] = "원격 서버 설정, 배포, 실행·종료, 상태 확인 및 Redis TTL 모니터링",
            ["로컬 서버 상태·실행 관리"] = "이 PC의 서버 프로세스 상태 확인, 실행·종료 및 로그 확인",
            ["원격 서버 배포·실행 관리 (ServerFleet)"] = "JSON에 등록된 원격 Windows/Linux 서버에 SSH 배포·실행·종료·상태 확인",
            ["서버 배포 스크립트 실행"] = "기존 서버 배포 자동화 스크립트 실행 (ServerFleet과 별개)",
            ["계정 서버 스택 시작"] = "로컬 계정 서버 관련 프로세스를 스크립트로 시작",
            ["로컬 게임 프로세스 종료 (주의)"] = "이 PC의 게임 서버 프로세스를 종료하는 별도 관리 도구",
            ["서버 배포 관리"] = "서버 패키지 생성·검증 및 배포 스크립트 실행",
            ["클라이언트 배포 관리"] = "GameViewer 런처 패키지 및 클라이언트 배포",
            ["정식 릴리스 관리"] = "공식 릴리스 배포 및 Release 패키지 무결성 검증",
            ["개발 패치 내보내기"] = "GameTool 변경 파일을 상대 경로 유지 ZIP으로 내보내기",
            ["서버 배포"] = "기존 서버 배포 스크립트 실행",
            ["클라이언트 배포"] = "GameViewer 런처 패키지 배포",
            ["정식 릴리스 배포"] = "기존 공식 릴리스 배포 절차",
            ["패키지 생성·검증"] = "Release 패키지 생성과 무결성 검사",
            ["GameTool 실행 로그"] = "GameTool 작업 실행 로그 및 오류 이력",
            ["배포·패키지 센터"] = "런처·서버 배포 및 패키지 생성·검증",
            ["클라이언트 빌드·게시"] = "GameViewer 클라이언트 빌드 및 게시 자동화",
            ["정식 릴리스 배포 관리"] = "정식 릴리스 배포 절차 관리",
            ["클라이언트 런처 패키지 배포"] = "GameViewer 런처 배포 패키지 생성 및 배포",
            ["패치 파일 내보내기"] = "클라이언트 패치 파일 내보내기",
            ["Release 빌드 관리"] = "Release 구성 빌드 관리 (빌드 전용)",
            ["Release 패키지 생성·검증"] = "Release 패키지 생성 및 기존 패키지 SHA-256 검증"
        };
        void Add(string title, Action action, bool requiresGameData = true)
        {
            var button = new Button { Text = title, Width = 220, Height = 36, TextAlign = ContentAlignment.MiddleLeft };
            if (toolActions.ContainsKey(title)) throw new InvalidOperationException("중복 도구 이름: " + title);
            toolActions.Add(title, action);
            toolRequirements.Add(title, requiresGameData);
            if (descriptions.TryGetValue(title, out var description))
            {
                menuHelp.SetToolTip(button, description);
                button.AccessibleDescription = description;
            }
            button.Click += (_, _) => RunTool(title);
            var contextMenu = new ContextMenuStrip();
            contextMenu.Opening += (_, _) =>
            {
                contextMenu.Items.Clear();
                contextMenu.Items.Add(pinnedTools.Contains(title) ? "★ 즐겨찾기 해제" : "☆ 즐겨찾기 추가", null, (_, _) =>
                {
                    if (!pinnedTools.Add(title)) pinnedTools.Remove(title);
                    SavePins(); RefreshPins();
                });
            };
            button.ContextMenuStrip = contextMenu;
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
        WorkflowAutomationDialog? workflowWindow = null;
        Group("프로젝트");
        Add("프로젝트 상태 점검", () => { using var dialog = new ProjectHealthDialog(FindRepositoryRoot(), loadedRoot); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("통합 개발 대시보드 / 원클릭 검증", () => { using var dialog = new DevelopmentDashboardDialog(FindRepositoryRoot(), loadedRoot); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("작업 자동화 / 예약", () =>
        {
            if (workflowWindow is { IsDisposed: false }) { workflowWindow.Show(); workflowWindow.Activate(); return; }
            workflowWindow = new WorkflowAutomationDialog(FindRepositoryRoot(), loadedRoot);
            workflowWindow.Show(this);
        }, requiresGameData: false);
        Add("통합 설정 관리", () => { using var dialog = new UnifiedSettingsDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("GameData 선택", () => { using var d = new FolderBrowserDialog(); if(d.ShowDialog(this)==DialogResult.OK) { data.Text=d.SelectedPath; RefreshMaps(); } }, requiresGameData: false);
        Add("새로 고침", RefreshMaps, requiresGameData: false);
        Group("월드 제작");
        Add("월드 탐색",()=>Launch(true));
        Add("맵 편집",()=>Launch(false));
        Add("월드 데이터", () => { try { using var editor = new WorldDataEditor(data.Text, SelectedMap()); editor.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } });
        Add("경관 편집", () => { using var editor = new LandscapeEditor(data.Text); editor.ShowDialog(this); });
        Add("청크·LOD·도로 통합 관리", () => { using var dialog = new WorldChunkDashboardDialog(data.Text); dialog.ShowDialog(this); });
        Add("Zone1 돌길 편집", () => { try { using var dialog = new RoadDesignDialog(data.Text); dialog.ShowDialog(this); } catch(Exception ex) { MessageBox.Show(this, ex.Message); } });
        Group("UI·리소스 제작");
        Add("기능창 편집", () => { using var editor = new WindowLayoutEditor(); editor.ShowDialog(this); }, requiresGameData: false);
        Add("아틀라스 자동 제작", () => { using var dialog = new AtlasStudioDialog(data.Text); dialog.ShowDialog(this); });
        Add("리소스 통합 검사", () => { using var dialog = new ResourceIntegrityDialog(FindRepositoryRoot(), loadedRoot); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("서버 관리");
        Add("LogServer 운영 관리", () => { using var dialog = new LogServerOperationsDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("로컬 서버 관리", () => { using var dialog = new ServerManagerDialog(data.Text, FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("원격 서버 관리 (ServerFleet)", () => { using var dialog = new ServerFleetDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("MySQL · Redis 관리 센터", () => { using var dialog = new DatabaseDiagnosticsDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("Redis 서버 생존 모니터", () => { using var dialog = new RedisHeartbeatMonitorDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("클라이언트 관리");
        Add("클라이언트 설정 관리", () => { using var dialog = new ClientSettingsDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("UI 편집", () => { using var editor = new LayoutEditor(ClientSettingsStore.FilePath(ClientSettingsStore.ResolveConfig(FindRepositoryRoot()), ClientSettingsStore.EngineFile)); editor.ShowDialog(this); }, requiresGameData: false);
        Add("뷰어 실행", () => { using var d = new ViewerLaunchDialog(data.Text, maps.SelectedItem as string, FindRepositoryRoot()); d.ShowDialog(this); }, requiresGameData: false);
        Group("빌드 관리");
        Add("통합 빌드", () => { using var dialog = new ProjectBuildDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("테스트 관리");
        Add("통합 테스트 센터", () => { using var dialog = new IntegratedTestDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("배포 관리");
        Add("서버 배포 관리", () => { using var dialog = new ServerDeploymentWorkspaceDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("클라이언트 배포 관리", () => { using var dialog = new LauncherPublishDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("정식 릴리스 관리", () => { using var dialog = new ReleaseDeploymentWorkspaceDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("개발 패치 내보내기", () => { using var dialog = new PatchExportDialog { StartPosition = FormStartPosition.CenterParent }; dialog.ShowDialog(this); }, requiresGameData: false);
        Group("진단·검증");
        Add("GameData 통합 검사", () => { using var dialog = new GameDataSafetyDialog(data.Text); dialog.ShowDialog(this); });
        var diagnosticActions = new System.Collections.Generic.List<DiagnosticCenterDialog.TaskEntry>
        {
            new DiagnosticCenterDialog.TaskEntry("충돌 / 이동 영역 검토", () => new NavigationReviewDialog(data.Text, maps.SelectedItem as string ?? SelectedMap()), true),
            new DiagnosticCenterDialog.TaskEntry("경로 미리보기", () => new RoutePreviewDialog(data.Text, SelectedMap()), true),
            new DiagnosticCenterDialog.TaskEntry("월드 데이터 검증", () => new WorldAuditDialog(data.Text), true),
            new DiagnosticCenterDialog.TaskEntry("클라이언트 데이터 비교", () => new ClientDataAuditDialog(data.Text), true),
            new DiagnosticCenterDialog.TaskEntry("맵 파이프라인 / 안전 관리", () => new MapPipelineDialog(data.Text), true),
            new DiagnosticCenterDialog.TaskEntry("GPU Water 시각 검토", () => new WaterAlphaReviewDialog(), false),
            new DiagnosticCenterDialog.TaskEntry("경관 백업 / 배포 검증", () => new LandscapeReleaseDialog(data.Text), true),
            new DiagnosticCenterDialog.TaskEntry("Tools 의존성 검사", () => new ToolDependencyAuditDialog(data.Text), true),
            new DiagnosticCenterDialog.TaskEntry("통합 환경 진단", () => new IntegrationHealthDialog(), false),
            new DiagnosticCenterDialog.TaskEntry("스크립트 중복·참조 검사", () => new ScriptAuditDialog(FindRepositoryRoot()), false),
            new DiagnosticCenterDialog.TaskEntry("맵·리소스 정리 검사", () => new ScriptOperationsDialog(FindRepositoryRoot(), false), false),
            new DiagnosticCenterDialog.TaskEntry("GameTool 운영 진단", () => new GameToolOperationsAuditDialog(FindRepositoryRoot()), false),
        };
        Add("통합 진단 센터", () => { using var dialog = new DiagnosticCenterDialog(diagnosticActions, () => loadedRoot != null); dialog.ShowDialog(this); }, requiresGameData: false);
        Group("성능·로그");
        Add("게임 경제 통계 대시보드", () => { using var dialog = new EconomyDashboardDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("게임 이벤트 · 경제 거래 조회", () => { using var dialog = new EventLogBrowserDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("통합 로그 관리", () => { using var dialog = new UnifiedLogDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("클라이언트 프레임 분석", () => { using var dialog = new ClientFrameAnalysisDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("통합 성능 모니터", () => { using var dialog = new UnifiedPerformanceDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("통합 오류 분석", () => { using var dialog = new IntegratedIncidentDialog(FindRepositoryRoot()); dialog.ShowDialog(this); }, requiresGameData: false);
        Add("GameTool 실행 로그", () => { using var dialog = new ExecutionLogDashboardDialog(); dialog.ShowDialog(this); }, requiresGameData: false);
        RefreshPins();
        void OpenCommandPalette()
        {
            using var palette = new ToolCommandPalette(toolActions.Keys, pinnedTools, recentTools);
            if (palette.ShowDialog(this) == DialogResult.OK && palette.SelectedTool is string selected)
                RunTool(selected);
        }
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(16) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        var workspaceHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        workspaceHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        workspaceHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var commandButton = new Button { Text = "⌕  명령 팔레트  Ctrl+Shift+P", AutoSize = true, Height = 34, AccessibleName = "명령 팔레트 열기" };
        commandButton.Click += (_, _) => OpenCommandPalette();
        workspaceHeader.Controls.Add(commandButton, 1, 0);
        workspaceHeader.Controls.Add(new Label { Text = "World Workspace", Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 18, FontStyle.Bold) }, 0, 0);
        content.Controls.Add(workspaceHeader, 0, 0);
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
        KeyDown += (_, e) => { if (e.Control && e.Shift && e.KeyCode == Keys.P) { OpenCommandPalette(); e.SuppressKeyPress = true; } else if (e.KeyCode == Keys.Escape && menuSearch.Focused) { menuSearch.Clear(); e.Handled = true; } else if (e.Control && e.KeyCode == Keys.K) { menuSearch.Focus(); menuSearch.SelectAll(); e.SuppressKeyPress = true; } else if(e.KeyCode == Keys.F5) { RefreshMaps(); e.Handled = true; } else if(e.Control && e.KeyCode == Keys.F) { search.Focus(); e.SuppressKeyPress = true; } };
        // Non-invasive document tabs: existing modal editors keep their original lifecycle.
        var documents = new MapWorkspaceTabs((command, path) =>
        {
            // Synchronize the selection before invoking the existing editor command.
            if (!string.Equals(loadedRoot, Path.GetDirectoryName(Path.GetDirectoryName(path)), StringComparison.OrdinalIgnoreCase))
            {
                status.Text = "현재 GameData에 속하지 않은 맵입니다. GameData를 다시 선택하세요.";
                return;
            }
            if (!maps.Items.Contains(path))
            {
                search.Clear();
                FilterMaps();
            }
            if (maps.Items.Contains(path)) maps.SelectedItem = path;
            else { status.Text = "맵 목록에 없는 파일입니다. F5로 새로 고침하세요."; return; }
            RunTool(command);
        });
        documents.AddLibrary(content);
        maps.ContextMenuStrip = new ContextMenuStrip();
        maps.ContextMenuStrip.Items.Add("맵 정보 탭으로 열기", null, (_, _) => OpenMapDocument());
        maps.ContextMenuStrip.Items.Add("월드 탐색기 실행", null, (_, _) => Launch(true));
        void OpenMapDocument()
        {
            if (maps.SelectedItem is not string path) return;
            documents.OpenMap(path);
            status.Text = "맵 정보 탭: " + Path.GetFileName(path);
        }
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.Enter) { OpenMapDocument(); e.SuppressKeyPress = true; }
            else if (e.Control && e.KeyCode == Keys.W && documents.CloseActiveDocument()) e.SuppressKeyPress = true;
        };
        workspace.Panel1.Controls.Add(navigation);
        workspace.Panel2.Controls.Add(documents);
        Controls.Add(workspace);
        Controls.Add(quickAccess);
        Controls.Add(status);
        StudioTheme.Apply(this);
        // Ensure newly created command surface follows the shared theme.
        commandButton.FlatAppearance.BorderColor = StudioTheme.Accent;
        StudioTheme.StylePrimary(commandButton);
        StudioTheme.StyleSecondary(status);
        StudioTheme.StyleSecondary(details);
        StudioTheme.StyleSecondary(summary);
        status.Padding = new Padding(10, 6, 6, 4);
        status.BorderStyle = BorderStyle.FixedSingle;
        var hints = new ToolTip { AutoPopDelay = 8000, InitialDelay = 500, ReshowDelay = 150, ShowAlways = true };
        hints.SetToolTip(commandButton, "Ctrl+Shift+P — 모든 도구를 검색하고 실행합니다.");
        hints.SetToolTip(menuSearch, "Ctrl+K — 왼쪽 도구 메뉴를 필터링합니다.");
        hints.SetToolTip(search, "Ctrl+F — 맵 목록을 검색합니다.");
        hints.SetToolTip(data, "GameData 폴더 경로를 입력하고 Enter를 누르세요.");
        menuSearch.AccessibleName = "도구 검색";
        search.AccessibleName = "맵 검색";
        maps.AccessibleName = "맵 목록";
        data.AccessibleName = "GameData 경로";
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
