using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class ClientSettingsDialog : Form
{
    readonly TabControl tabs = new() { Dock = DockStyle.Fill, SizeMode = TabSizeMode.Fixed,
        ItemSize = new Size(218, 34), DrawMode = TabDrawMode.OwnerDrawFixed };
    readonly SettingsPage viewer, engine, user;

    internal ClientSettingsDialog(string repositoryRoot)
    {
        string config = ClientSettingsStore.ResolveConfig(repositoryRoot);
        Text = "클라이언트 설정 관리"; StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1250, 820); MinimumSize = new Size(980, 620); AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("맑은 고딕", 9F);
        viewer = new SettingsPage(repositoryRoot, config, ClientSettingsStore.ViewerFile);
        engine = new SettingsPage(repositoryRoot, config, ClientSettingsStore.EngineFile);
        user = new SettingsPage(repositoryRoot, config, ClientSettingsStore.UserFile);
        tabs.TabPages.Add(new TabPage("클라이언트 설정 (GameViewer)") { Controls = { viewer } });
        tabs.TabPages.Add(new TabPage("엔진 설정 (EngineSettings)") { Controls = { engine } });
        tabs.TabPages.Add(new TabPage("사용자 기본 설정 (UserSettings)") { Controls = { user } });
        tabs.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= tabs.TabCount) return;
            var rect = tabs.GetTabRect(e.Index); bool selected = e.Index == tabs.SelectedIndex;
            using var fill = new SolidBrush(selected ? Color.White : Color.FromArgb(241, 244, 248));
            e.Graphics.FillRectangle(fill, rect);
            if (selected)
            {
                using var accent = new SolidBrush(Color.FromArgb(39, 111, 192));
                e.Graphics.FillRectangle(accent, rect.Left + 3, rect.Bottom - 4, rect.Width - 6, 4);
            }
            using var font = new Font("맑은 고딕", 7F, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, font, rect,
                selected ? Color.FromArgb(28, 92, 166) : Color.FromArgb(75, 88, 104),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
        Controls.Add(tabs);
        Controls.Add(new Label { Dock = DockStyle.Top, Height = 32, TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0), Text = "소스 Config 설정 관리 — 실행 중인 클라이언트나 기존 배포 파일에는 자동 적용하지 않습니다." });
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            var active = tabs.SelectedIndex switch { 0 => viewer, 1 => engine, _ => user };
            if (e.KeyCode == Keys.F5) { active.Run(active.Reload); e.SuppressKeyPress = true; }
            if (e.Control && e.KeyCode == Keys.S) { active.Run(active.Save); e.SuppressKeyPress = true; }
        };
        FormClosing += (_, e) =>
        {
            bool committed = viewer.FinishEdit() & engine.FinishEdit() & user.FinishEdit();
            if ((!committed || viewer.Dirty || engine.Dirty || user.Dirty) && MessageBox.Show(this,
                "저장하지 않은 설정 변경을 버리고 닫을까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question)
                != DialogResult.Yes) e.Cancel = true;
        };
        ToolTheme.Apply(this);
    }

    sealed class SettingsPage : UserControl
    {
        const string Missing = "(미설정)";
        const int ActionHeight = 30;
        const int ValueColumn = 3;
        readonly string repositoryRoot, config, name, path;
        readonly bool isEngine, isViewer, isUser;
        readonly DataGridView fields = Grid(), servers = Grid();
        readonly Label state = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        readonly List<Button> editActions = new();
        JsonObject? document;
        byte[]? snapshot;
        bool snapshotReady, loading, serversChanged;
        public bool Dirty { get; private set; }

        sealed record Field(string? Group, string Key, JsonNode? Sample, string Initial);
        // Display metadata only: JSON keys, values, types and save behavior remain unchanged.
        sealed record FieldHelp(string Category, string Title, string Description);
        static FieldHelp Describe(string? group, string key) => (group, key) switch
        {
            (null, "Host") => new("서버 접속", "서버 주소", "기본 접속 서버의 IP 주소 또는 호스트 이름입니다."),
            (null, "Port") => new("서버 접속", "서버 포트", "기본 서버의 접속 포트입니다. 허용 범위: 1~65535."),
            (null, "ConnectTimeoutMs") => new("서버 접속", "접속 제한 시간", "서버 연결을 기다리는 최대 시간입니다. 단위: ms (1000 = 1초)."),
            (null, "UseAccount") => new("로그인 / 캐릭터", "계정 로그인 사용", "true이면 계정 서버를 이용하는 로그인 절차를 사용합니다."),
            (null, "CharId") => new("로그인 / 캐릭터", "기본 캐릭터 ID", "직접 접속 시 사용하는 캐릭터 식별자입니다. 다중 실행 시 슬롯 번호가 더해질 수 있습니다."),
            (null, "ZoneId") => new("로그인 / 캐릭터", "접속 존 ID", "접속 시 사용할 월드 존의 식별자입니다. 현재 프로젝트의 기본 존은 1입니다."),
            (null, "HeroId") => new("로그인 / 캐릭터", "영웅 ID", "영웅 선택 생략 또는 직접 접속에 사용할 영웅 식별자입니다."),
            (null, "SkipHeroSelect") => new("로그인 / 캐릭터", "영웅 선택 생략", "true이면 시작 화면의 영웅 선택을 생략하고 HeroId로 접속합니다."),
            (null, "MultiInstance") => new("실행 / 개발", "다중 실행 허용", "동일 PC에서 여러 GameViewer를 실행할 때 슬롯별 캐릭터 ID를 사용하도록 합니다."),
            (null, "Auto") => new("실행 / 개발", "자동 전투", "true이면 월드 입장 시 자동 전투를 기본으로 켭니다."),
            (null, "AdminTool") => new("실행 / 개발", "관리자 도구 표시", "게임 내 관리자 도구를 표시합니다. 실제 명령 실행은 서버 권한 및 설정에 따릅니다."),
            (null, "MoveIntervalMs") => new("네트워크", "이동 요청 간격", "이동 요청을 보내는 최소 간격입니다. 단위: ms."),
            (null, "DataDir") => new("데이터 경로", "게임 데이터 폴더", "게임 데이터의 기준 경로입니다. 상대 경로 또는 실제 경로를 지정합니다."),

            (null, "Version") => new("기본", "설정 버전", "JSON 설정 형식의 버전입니다. 현재 지원 버전은 1이며 수정할 수 없습니다."),
            ("Graphics", "Enable3D") => new("3D 렌더링", "3D 렌더링 사용", "3D 배경, 캐릭터와 몬스터 등 3D 렌더링 기능의 상위 스위치입니다."),
            ("Graphics", "Enable3DZone") => new("3D 렌더링", "3D 월드 사용", "월드 존을 3D/OpenGL 경로로 렌더링합니다. Enable3D가 켜져 있어야 합니다."),
            ("Graphics", "Enable3DMonster") => new("3D 렌더링", "3D 몬스터 사용", "몬스터의 3D 모델 렌더링을 사용합니다. Enable3D 및 렌더러 지원이 필요합니다."),
            ("Graphics", "EnablePanda") => new("3D 렌더링", "판다 펫 사용", "판다 펫 3D 모델의 로딩과 렌더링에 사용하는 스위치입니다."),
            ("Graphics", "EnableForestBackdrop") => new("3D 렌더링", "3D 시작 숲 배경", "시작 화면의 숲 배경을 3D로 표시합니다. Enable3D가 켜져 있어야 합니다."),

            ("Graphics", "EnableGpuGroundRendering") => new("GPU 월드 / 지형", "GPU 지형 렌더링", "지원되는 환경에서 지형을 GPU 경로로 그립니다. 조건이 맞지 않으면 기존 렌더링 경로를 사용합니다."),
            ("Graphics", "EnableGpuGroundChunkRecovery") => new("GPU 월드 / 지형", "지형 청크 복구", "GPU 캐시에 없는 화면 내 지형 청크를 제한적으로 복구합니다. GPU 지형 경로에 관련된 옵션입니다."),
            ("Graphics", "EnableGpuWorldObjectRuns") => new("GPU 월드 / 지형", "월드 오브젝트 GPU 처리", "조건에 맞는 월드 오브젝트 렌더링 구간을 GPU에서 처리합니다. 명시적 false는 자동 활성화하지 않습니다."),
            ("Graphics", "EnableGpuWater") => new("GPU 월드 / 지형", "GPU 수면", "GPU 수면 표현을 사용합니다. 3D 렌더링 및 지원되는 렌더러가 필요합니다."),

            ("Graphics", "EnableSceneFramebuffer") => new("화면 / 후처리", "장면 프레임버퍼", "장면 렌더링에 별도 프레임버퍼(FBO)를 사용합니다. GPU 메모리 및 처리 부하가 늘 수 있습니다."),
            ("Graphics", "EnablePostProcessing") => new("화면 / 후처리", "후처리 효과", "지원되는 장면에서 렌더링 후 화면 효과를 적용합니다. GPU 부하가 늘 수 있습니다."),
            ("Graphics", "EnablePbr") => new("화면 / 후처리", "물리 기반 렌더링 (PBR)", "지원되는 3D 모델의 재질 및 조명 계산에 물리 기반 렌더링을 사용합니다."),
            ("Graphics", "EnableGlUi") => new("UI / 이미지 최적화", "OpenGL UI", "지원되는 환경에서 OpenGL 기반 UI 렌더링 경로를 사용합니다."),
            ("Graphics", "EnableDirectAtlas") => new("UI / 이미지 최적화", "Atlas 직접 참조", "지원되는 이미지 렌더링에서 Atlas의 직접 참조 경로를 사용합니다."),
            ("Graphics", "EnableTextCache") => new("UI / 이미지 최적화", "텍스트 캐시", "반복되는 텍스트 렌더링 결과를 캐시하여 다시 그리는 비용을 줄입니다."),

            ("Graphics", "EnableHqTerrain") => new("고품질 지형 / LOD", "고해상도 지형", "지원되는 존에서 고해상도 지형 타일을 사용합니다. 생성 시간과 메모리 사용량이 늘 수 있습니다."),
            ("Graphics", "EnableHqLod") => new("고품질 지형 / LOD", "지형 LOD", "화면 거리와 확대 수준에 따른 지형 상세도 경로를 사용합니다."),
            ("Graphics", "EnableHqOcclusion") => new("고품질 지형 / LOD", "캐릭터 가림 개선", "월드 오브젝트와 캐릭터의 가림 표현을 개선하는 옵션입니다."),
            ("Graphics", "EnableHqAsync") => new("성능 / 캐시", "비동기 지형 생성", "지형 준비 작업을 비동기로 처리하여 화면 스레드의 대기를 줄입니다."),
            ("Graphics", "EnableHqGpuCache") => new("성능 / 캐시", "GPU 저장 공간 재사용", "지원되는 GPU 지형 저장 공간을 캐시하거나 재사용하여 반복 할당 비용을 줄입니다."),
            ("Graphics", "EnableHqDiskCache") => new("성능 / 캐시", "지형 디스크 캐시", "지형 렌더링용 생성 결과를 디스크에 캐시하여 재사용합니다."),
            ("Graphics", "EnableAsyncMonsterReadback") => new("성능 / 캐시", "몬스터 비동기 읽기", "지원되는 조건에서 몬스터 렌더링 결과의 GPU 읽기 대기를 줄입니다."),

            ("Graphics", "EnableHqLight") => new("조명 / 텍스처", "환경광 보정", "고품질 환경광 표현을 사용합니다. GPU 처리 부하가 늘 수 있습니다."),
            ("Graphics", "EnableHqShadows") => new("조명 / 텍스처", "고품질 그림자", "고품질 그림자 표현을 사용합니다. 장면 및 기기 성능에 영향을 줄 수 있습니다."),
            ("Graphics", "HqAnisotropy") => new("조명 / 텍스처", "비등방성 필터링", "비스듬히 보이는 텍스처의 선명도를 개선합니다. 설정 범위 1~16; 실제 적용은 GPU 지원에 따릅니다."),
            ("Camera", "Pitch") => new("카메라", "카메라 기울기", "카메라의 수직 기울기(도)입니다. null은 엔진 자동값, 유효 각도는 25~85도입니다."),
            ("Camera", "Fov") => new("카메라", "카메라 시야각", "카메라의 시야각(도)입니다. null은 엔진 자동값, 유효 각도는 15~70도입니다."),
            ("PostProcessing", "MediumBloomStrength") => new("후처리 / Bloom", "중간 품질 Bloom", "중간 그래픽 품질의 빛 번짐 강도입니다. 엔진 적용 범위 0~0.5."),
            ("PostProcessing", "HighBloomStrength") => new("후처리 / Bloom", "높은 품질 Bloom", "높은 그래픽 품질의 빛 번짐 강도입니다. 엔진 적용 범위 0~0.5."),
            ("Diagnostics", "EnablePerformanceLog") => new("진단 / 로그", "성능 로그 기록", "프레임 및 렌더링 성능 분석 로그를 기록하는 개발용 스위치입니다."),
            ("View", "Quality") => new("화면 품질", "그래픽 품질", "0: 낮음, 1: 중간, 2: 높음. 엔진 기능 스위치에는 영향을 주지 않습니다."),
            ("View", "UiScalePercent") => new("HUD / UI", "UI 배율", "UI 크기 백분율 (100~150)."),
            ("View", "TopHudScalePercent") => new("HUD / UI", "상단 HUD 배율", "상단 HUD 배율 (100~150%)."),
            ("View", "CombatHudScalePercent") => new("HUD / UI", "전투 HUD 배율", "전투 HUD 배율 (100~150%)."),
            ("View", "DockScalePercent") => new("HUD / UI", "메뉴 배율", "메뉴 버튼 배율 (100~150%)."),
            ("View", "TrackerScalePercent") => new("HUD / UI", "퀘스트 알림창 배율", "퀘스트 추적창 배율 (100~150%)."),
            ("View", "SfxOn") => new("소리", "효과음 사용", "게임 효과음 사용 여부."),
            ("View", "VolumePercent") => new("소리", "효과음 크기", "효과음 음량 (0~100%)."),
            ("View", "BgmOn") => new("소리", "배경음악 사용", "배경음악 사용 여부."),
            ("View", "BgmVolumePercent") => new("소리", "배경음악 크기", "배경음악 음량 (0~100%)."),
            ("View", "ShowFps") => new("화면 품질", "FPS / 통신 정보", "정보 패널에 FPS와 통신 정보를 표시합니다."),
            ("View", "ShowDamageNumbers") => new("화면 품질", "피해 숫자 표시", "전투 피해 숫자를 표시합니다."),
            ("View", "ShowScreenFx") => new("화면 품질", "화면 효과", "저체력 테두리, 피격 화면 효과를 표시합니다."),
            ("View", "WeatherOn") => new("화면 품질", "날씨 / 낮밤 효과", "날씨와 시간대 색조 효과를 표시합니다."),
            ("View", "ReduceShake") => new("화면 품질", "화면 흔들림 줄이기", "화면 흔들림을 약하게 합니다."),
            ("View", "FeedbackPercent") => new("화면 품질", "타격감 강도", "타격감 효과의 강도 (0~150%)."),
            ("View", "MiniMapZoom") => new("미니맵", "미니맵 확대", "미니맵 확대 단계 (1~4)."),
            ("View", "MapShowMonsters") => new("미니맵", "몬스터 표시", "지도에서 몬스터 표시 여부."),
            ("View", "MapShowBosses") => new("미니맵", "보스 표시", "지도에서 보스 표시 여부."),
            ("View", "MapShowNpcs") => new("미니맵", "NPC 표시", "지도에서 NPC 표시 여부."),
            ("View", "MapShowRegions") => new("미니맵", "지역 표시", "지도에서 지역 표시 여부."),
            ("View", "AutoPotionHp") => new("자동 사용", "체력 물약 자동 사용", "HP가 지정 기준 미만인 경우 자동 사용합니다."),
            ("View", "AutoPotionHpPercent") => new("자동 사용", "체력 물약 기준", "최대 HP 대비 기준 비율 (10~90%)."),
            ("View", "AutoPotionMp") => new("자동 사용", "마나 물약 자동 사용", "MP가 지정 기준 미만인 경우 자동 사용합니다."),
            ("View", "AutoPotionMpPercent") => new("자동 사용", "마나 물약 기준", "최대 MP 대비 기준 비율 (10~90%)."),
            ("View", "AutoPickup") => new("자동 사용", "자동 아이템 줍기", "가까운 지면 아이템 자동 획득 여부."),
            ("View", "PotionPolicy") => new("자동 사용", "물약 우선순위", "0: 일반 먼저, 1: 고급 먼저, 2: 위급할 때만 고급."),
            ("View", "AutoLogin") => new("로그인", "자동 로그인 기본값", "기존 로그인 방식의 자동 로그인 선택 기본값입니다. 토큰이나 계정 정보는 저장하지 않습니다."),
            _ => new(group ?? "기타", key, "기존 JSON 설정 항목입니다.")
        };

        // All action buttons have the same explicit height and text-based width.
        Button AlignAction(Button button, int minimumWidth = 76)
        {
            button.AutoSize = false;
            button.Margin = new Padding(3);
            button.Padding = Padding.Empty;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Height = ActionHeight;
            button.Width = Math.Max(minimumWidth, TextRenderer.MeasureText(button.Text, Font).Width + 26);
            return button;
        }

        TableLayoutPanel ConfigPathRow(TextBox file)
        {
            // The field shows the JSON file, but navigation targets its directory.
            var open = AlignAction(OutputFolderButton.Create(() => config), 112);
            open.AccessibleDescription = "설정 파일의 Config 폴더를 Windows 파일 탐색기로 열기";
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                Margin = Padding.Empty, Padding = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, open.Width + open.Margin.Horizontal));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            file.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            open.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            row.Controls.Add(file, 0, 0);
            row.Controls.Add(open, 1, 0);
            return row;
        }

        static DataGridView Grid() => new()
        {
            Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.CellSelect, MultiSelect = false, EditMode = DataGridViewEditMode.EditOnEnter
        };
        internal SettingsPage(string repositoryRoot, string config, string name)
        {
            this.repositoryRoot = repositoryRoot; this.config = config; this.name = name; path = ClientSettingsStore.FilePath(config, name);
            isEngine = name == ClientSettingsStore.EngineFile;
            isViewer = name == ClientSettingsStore.ViewerFile;
            isUser = name == ClientSettingsStore.UserFile;
            Dock = DockStyle.Fill;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = isViewer ? 7 : 5, Padding = new Padding(8) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, isViewer ? 65 : 100));
            if (isViewer)
            {
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
            }
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            var file = new TextBox { ReadOnly = true, Text = path, Width = 700 };
            layout.Controls.Add(ConfigPathRow(file), 0, 0);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true };
            void Add(string title, Action action, bool requiresDocument = false)
            {
                var button = AlignAction(new Button { Text = title });
                button.Click += (_, _) => Run(action);
                actions.Controls.Add(button); if (requiresDocument) editActions.Add(button);
            }
            Add("다시 읽기 (F5)", Reload); Add("신규 생성", New);
            Add("설정 검증", Verify, true); Add("JSON 미리보기 / 변경 비교", Preview, true);
            Add("기본값 복원", ResetKnown, true);
            if (isEngine) Add("저부하 프리셋", LowLoad, true);
            Add("백업 복원", Restore);
            actions.Controls.Add(AlignAction(OutputFolderButton.Create(() => ClientSettingsStore.BackupFolder(config, name), "백업 폴더 열기")));
            Add("저장 (Ctrl+S)", Save, true);
            layout.Controls.Add(actions, 0, 1);
            layout.Controls.Add(new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                Text = isEngine ? "엔진 설정 — true: 사용 / false: 사용 안 함 / 미설정: 파일에 없음 / Camera의 null: 자동값"
                    : isUser ? "사용자 기본 설정 — 신규 사용자 초기값입니다. 기존 개인 설정(LocalAppData)과 이전 설정은 덮어쓰지 않습니다."
                    : "클라이언트 설정 — true: 사용 / false: 사용 안 함 / 미설정: 파일에 없음 · 운영 서버 주소를 확인하세요." }, 0, 2);
            fields.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            fields.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
            fields.ShowCellToolTips = true;
            void AddFieldColumn(string title, float weight, int minimum, bool readOnly, bool wrap)
            {
                fields.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = title, ReadOnly = readOnly, FillWeight = weight, MinimumWidth = minimum,
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                    DefaultCellStyle = new DataGridViewCellStyle
                    {
                        WrapMode = wrap ? DataGridViewTriState.True : DataGridViewTriState.False,
                        Alignment = DataGridViewContentAlignment.MiddleLeft,
                        Padding = new Padding(2, 3, 2, 3)
                    }
                });
            }
            AddFieldColumn("분류", 13, 105, true, true);
            AddFieldColumn("설정명", 16, 125, true, true);
            AddFieldColumn("JSON 키", 23, 175, true, true);
            AddFieldColumn("값 (수정 가능)", 12, 100, false, false);
            AddFieldColumn("상세 설명", 36, 230, true, true);
            fields.CellValueChanged += (_, _) => Changed();
            fields.CurrentCellDirtyStateChanged += (_, _) => { if (fields.IsCurrentCellDirty && fields.CurrentCell is DataGridViewComboBoxCell) fields.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            fields.DataError += (_, e) => { e.ThrowException = false; state.Text = "입력값을 확인하세요."; };
            layout.Controls.Add(fields, 0, 3);
            if (isViewer)
            {
                var serverBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
                serverBar.Controls.Add(new Label { Text = "접속 서버 선택 목록 (Servers)", AutoSize = true, Margin = new Padding(5, 8, 8, 0) });
                var add = AlignAction(new Button { Text = "서버 추가" });
                var remove = AlignAction(new Button { Text = "선택 서버 삭제" });
                add.Click += (_, _) => Run(() =>
                {
                    FinishEdit(); int index = servers.Rows.Add("새 서버", "127.0.0.1", "7000");
                    servers.Rows[index].Tag = new JsonObject(); servers.CurrentCell = servers.Rows[index].Cells[0];
                    serversChanged = true; Changed();
                });
                remove.Click += (_, _) => Run(() =>
                {
                    FinishEdit();
                    if (servers.CurrentRow is { } row && MessageBox.Show(this, "선택한 서버를 목록에서 삭제할까요?", name,
                        MessageBoxButtons.YesNo) == DialogResult.Yes)
                    { servers.Rows.Remove(row); serversChanged = true; Changed(); }
                });
                editActions.Add(add); editActions.Add(remove); serverBar.Controls.Add(add); serverBar.Controls.Add(remove);
                foreach (string title in new[] { "서버 이름 (Name)", "서버 주소 (Host)", "접속 포트 (Port)" })
                    servers.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, SortMode = DataGridViewColumnSortMode.NotSortable });
                servers.CellValueChanged += (_, _) => { if (!loading) serversChanged = true; Changed(); };
                layout.Controls.Add(serverBar, 0, 4); layout.Controls.Add(servers, 0, 5);
            }
            layout.Controls.Add(state, 0, isViewer ? 6 : 4); Controls.Add(layout);
            Run(LoadDisk);
        }

        internal void Run(Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                state.Text = "오류: " + ex.Message;
                MessageBox.Show(this, ex.Message, name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        void Changed()
        {
            if (!loading) { Dirty = true; state.Text = "변경됨 — 저장 전"; }
        }
        internal bool FinishEdit() => fields.EndEdit() && (!isViewer || servers.EndEdit());
        bool Discard()
        {
            bool committed = FinishEdit();
            return (committed && !Dirty) || MessageBox.Show(this, "저장하지 않은 변경을 버릴까요?", name,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }
        void EnableEditing(bool enabled)
        {
            fields.Enabled = servers.Enabled = enabled;
            foreach (var button in editActions) button.Enabled = enabled;
        }

        void CheckConfig()
        {
            if (!string.Equals(ClientSettingsStore.ResolveConfig(repositoryRoot), config, StringComparison.OrdinalIgnoreCase))
                throw new IOException("ProjectHealthSettings.json의 GameViewer 경로가 변경되었습니다. 창을 다시 열어 주세요.");
        }

        void LoadDisk()
        {
            loading = true; snapshotReady = false; document = null; Dirty = false;
            fields.Rows.Clear(); servers.Rows.Clear(); EnableEditing(false);
            try
            {
                CheckConfig();
                snapshot = ClientSettingsStore.Read(ClientSettingsStore.FilePath(config, name));
                snapshotReady = true;
                if (snapshot == null) { state.Text = "파일 없음 — 신규 생성 버튼으로 초안을 만드세요."; return; }
                var parsed = ClientSettingsStore.Parse(snapshot);
                Populate(parsed, false, "읽기 완료 — " + name);
            }
            finally { loading = false; }
        }

        internal void Reload() { if (Discard()) LoadDisk(); }
        void New()
        {
            if (!snapshotReady) throw new IOException("파일 상태를 다시 읽어 주세요.");
            if (snapshot != null) throw new InvalidOperationException("파일이 이미 존재합니다. 기본값 복원 또는 편집을 사용하세요.");
            if (!Discard()) return;
            Populate(ClientSettingsStore.Defaults(name), true, "신규 초안 — 저장 시 파일을 생성합니다.");
        }

        void Populate(JsonObject parsed, bool dirty, string message)
        {
            loading = true; document = null; EnableEditing(false);
            try
            {
                fields.Rows.Clear(); servers.Rows.Clear();
                var template = ClientSettingsStore.Defaults(name);
                void FieldRow(string? group, string key, JsonNode? sample, JsonObject source)
                {
                    bool exists = ClientSettingsStore.Has(source, key);
                    string value = exists ? ClientSettingsStore.Display(ClientSettingsStore.Get(source, key)) : Missing;
                    FieldHelp help = Describe(group, key);
                    int i = fields.Rows.Add(help.Category, help.Title, key, value, help.Description);
                    var row = fields.Rows[i];
                    string jsonPath = group == null ? key : group + "." + key;
                    foreach (DataGridViewCell cell in row.Cells)
                        cell.ToolTipText = jsonPath + " — " + help.Description;
                    if (sample is JsonValue v && v.TryGetValue<bool>(out _))
                    {
                        var combo = new DataGridViewComboBoxCell { FlatStyle = FlatStyle.Flat };
                        combo.Items.AddRange(Missing, "true", "false");
                        if (!combo.Items.Contains(value)) combo.Items.Add(value); // show invalid existing value for repair
                        row.Cells[ValueColumn] = combo; combo.Value = value;
                        combo.ToolTipText = jsonPath + " — " + help.Description;
                    }
                    if (key == "Version" && !isViewer) row.Cells[ValueColumn].ReadOnly = true;
                    row.Tag = new Field(group, key, sample, value);
                }
                // Group related rows together without changing the JSON order or key identity.
                var entries = new List<(string? Group, string Key, JsonNode? Sample, JsonObject Source)>();
                foreach (var pair in template)
                {
                    if (pair.Value is JsonObject sub)
                    {
                        var source = ClientSettingsStore.Group(parsed, pair.Key, false);
                        foreach (var item in sub) entries.Add((pair.Key, item.Key, item.Value, source));
                    }
                    else if (pair.Value is not JsonArray) entries.Add((null, pair.Key, pair.Value, parsed));
                }
                foreach (var category in entries.GroupBy(entry => Describe(entry.Group, entry.Key).Category))
                    foreach (var entry in category)
                        FieldRow(entry.Group, entry.Key, entry.Sample, entry.Source);
                if (isViewer && ClientSettingsStore.Has(parsed, "Servers"))
                {
                    if (ClientSettingsStore.Get(parsed, "Servers") is not JsonArray array) throw new InvalidDataException("Servers는 배열이어야 합니다.");
                    foreach (var item in array)
                    {
                        if (item is not JsonObject server) throw new InvalidDataException("Servers는 서버 객체 배열이어야 합니다.");
                        string Value(string key) => ClientSettingsStore.Has(server, key)
                            ? ClientSettingsStore.Display(ClientSettingsStore.Get(server, key)) : "";
                        int i = servers.Rows.Add(Value("Name"), Value("Host"), Value("Port"));
                        servers.Rows[i].Tag = server;
                    }
                }
                document = parsed; serversChanged = false; Dirty = dirty; state.Text = message;
                EnableEditing(true);
            }
            finally { loading = false; }
        }

        JsonObject CaptureDocument()
        {
            if (!FinishEdit()) throw new InvalidDataException("편집 중인 값을 확인하세요.");
            if (document == null) throw new InvalidOperationException("먼저 설정을 읽거나 생성하세요.");
            var result = (JsonObject)document.DeepClone();
            foreach (DataGridViewRow row in fields.Rows)
            {
                if (row.Tag is not Field field) continue;
                string edited = Convert.ToString(row.Cells[ValueColumn].Value) ?? "";
                if (edited == field.Initial) continue;
                var source = field.Group == null ? result : ClientSettingsStore.Group(result, field.Group, edited != Missing);
                if (edited == Missing) source.Remove(ClientSettingsStore.Key(source, field.Key));
                else ClientSettingsStore.Set(source, field.Key, ClientSettingsStore.ParseValue(field.Key, field.Sample, edited));
            }
            if (isViewer && serversChanged)
            {
                var array = new JsonArray();
                foreach (DataGridViewRow row in servers.Rows)
                {
                    var server = row.Tag is JsonObject old ? (JsonObject)old.DeepClone() : new JsonObject();
                    string Value(int i) => Convert.ToString(row.Cells[i].Value) ?? "";
                    ClientSettingsStore.Set(server, "Name", JsonValue.Create(Value(0)));
                    ClientSettingsStore.Set(server, "Host", JsonValue.Create(Value(1)));
                    ClientSettingsStore.Set(server, "Port", ClientSettingsStore.ParseValue("Servers.Port", JsonValue.Create(7000L), Value(2)));
                    array.Add(server);
                }
                ClientSettingsStore.Set(result, "Servers", array);
            }
            return result;
        }

        void Verify()
        {
            ClientSettingsStore.Validate(name, CaptureDocument());
            state.Text = "설정 검증 통과 — JSON 구조, 자료형, 입력 범위 (실제 접속/렌더링은 별도)";
            MessageBox.Show(this, state.Text, name);
        }
        void Preview()
        {
            var after = CaptureDocument();
            using var previewFont = new Font("맑은 고딕", 10F);
            using var form = new Form { Text = name + " — 원본 / 변경 JSON", Size = new Size(1050, 700),
                StartPosition = FormStartPosition.CenterParent };
            var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            table.Controls.Add(new Label { Text = "읽은 원본 (표시용 정렬)", Dock = DockStyle.Fill }, 0, 0);
            table.Controls.Add(new Label { Text = "저장 예정", Dock = DockStyle.Fill }, 1, 0);
            TextBox Box(string text) => new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                WordWrap = false, ScrollBars = ScrollBars.Both, Font = previewFont,
                Text = text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine) };
            string original = snapshot == null ? "(파일 없음)" : ClientSettingsStore.PreviewOriginal(snapshot);
            table.Controls.Add(Box(original), 0, 1);
            table.Controls.Add(Box(after.ToJsonString(ClientSettingsStore.Pretty)), 1, 1);
            form.Controls.Add(table); ToolTheme.Apply(form); form.ShowDialog(this);
        }
        void ResetKnown()
        {
            var result = CaptureDocument();
            if (!isViewer && ClientSettingsStore.Has(result, "Version") && ClientSettingsStore.Display(ClientSettingsStore.Get(result, "Version")) != "1")
                throw new InvalidDataException("지원하지 않는 설정 Version입니다.");
            if (MessageBox.Show(this, "첨부된 개발 기본값으로 알려진 항목을 복원할까요? 추가 속성과 기존 서버 목록은 유지됩니다.", name,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ClientSettingsStore.RestoreKnown(result, ClientSettingsStore.Defaults(name));
            Populate(result, true, "기본값 복원 초안 — 저장 전");
        }
        void LowLoad()
        {
            var result = CaptureDocument();
            if (MessageBox.Show(this, "PBR, GPU Water, 후처리, HQ Shadow/Light/Terrain을 끕니다. 3D/LOD와 다른 설정은 유지합니다.", name,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ClientSettingsStore.LowLoad(result);
            Populate(result, true, "저부하 프리셋 초안 — 저장 전");
        }
        void Restore()
        {
            if (!snapshotReady) throw new IOException("파일 상태를 다시 읽으세요.");
            if (!Discard()) return;
            string folder = ClientSettingsStore.BackupFolder(config, name);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("저장된 백업이 없습니다.");
            using var picker = new OpenFileDialog { InitialDirectory = folder, Filter = "JSON 백업|*.json", CheckFileExists = true, RestoreDirectory = true };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(picker.FileName)), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("현재 설정 파일의 백업 폴더에서 선택하세요.");
            var recovered = ClientSettingsStore.Parse(File.ReadAllBytes(picker.FileName));
            ClientSettingsStore.Validate(name, recovered);
            Populate(recovered, true, "백업 복원 초안 — 저장 버튼을 눌러 적용하세요.");
        }
        internal void Save()
        {
            if (!snapshotReady) throw new IOException("파일 상태를 다시 읽으세요.");
            var result = CaptureDocument(); ClientSettingsStore.Validate(name, result);
            if (MessageBox.Show(this, path + "\n\n" + (snapshot == null ? "새 설정 파일을 생성할까요?" : "기존 파일을 백업하고 저장할까요?"),
                name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            CheckConfig();
            string? backup = ClientSettingsStore.Save(config, name, result, snapshot);
            LoadDisk();
            state.Text = backup == null ? "신규 설정 저장 완료" : "저장 완료 | 백업: " + Path.GetFileName(backup);
        }
    }
}
