using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Configuration-driven unified build workspace.</summary>
internal sealed class ProjectBuildDialog : Form
{
    private readonly string root, stateDir;
    private ProjectHealthSettingsLoader? loader;
    private bool updating;
    private CancellationTokenSource? running;
    private readonly TreeView tree = new() { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, ShowNodeToolTips = true };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 105 };
    private readonly ComboBox operation = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly CheckBox stopOnError = new() { Text = "실패 시 중단", AutoSize = true, Checked = true, Margin = new Padding(8, 9, 3, 0) };
    private readonly CheckBox restore = new() { Text = "NuGet 복원 허용", AutoSize = true, Checked = true, Margin = new Padding(8, 9, 3, 0) };
    private readonly Button changed = ButtonOf("변경 대상 선택");
    private readonly Button previewPlan = ButtonOf("계획 미리보기"), groupRecommended = ButtonOf("그룹 권장"),
        run = ButtonOf("빌드 실행"), cancel = ButtonOf("중지"), retry = ButtonOf("실패·미실행 다시 실행"),
        refresh = ButtonOf("새로 고침"), recommended = ButtonOf("권장 전체"), all = ButtonOf("모두 선택"),
        none = ButtonOf("선택 해제"), settings = ButtonOf("설정 파일"), performance = ButtonOf("빌드 성능 측정");
    private readonly RichTextBox log = new() { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, DetectUrls = false, Font = new Font("Consolas", 9) };
    private readonly DataGridView results = Grid(), errors = Grid();
    private readonly ListBox history = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label selectionStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1 };
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly Queue<(string Path, string Line)> pending = new();
    private readonly object pendingGate = new();
    private int pendingCharacters;
    private long droppedPending;
    private bool diagnosticLimitReported;
    private const int MaxPendingCharacters = 2 * 1024 * 1024, MaxPendingLines = 4000, MaxDiagnosticRows = 3000;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 80 };
    private readonly HashSet<string> diagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> recommendedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BuildSelection> retrySelections = new();
    private string? retryConfig, retryOperation;
    private bool retryRestore, retryStop;

    internal sealed class SavedSelection
    {
        public string[] Keys { get; set; } = Array.Empty<string>();
        public string? Configuration { get; set; }
        public string? Operation { get; set; }
        public bool Restore { get; set; } = true;
        public bool StopOnError { get; set; } = true;
    }

    internal ProjectBuildDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        stateDir = DevelopmentWorkspaceService.StateDirectory(root, "UnifiedBuild");
        Text = "통합 빌드";
        Size = new Size(1200, 790);
        MinimumSize = new Size(880, 610);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        BuildLayout();
        ToolTheme.Apply(this);
        timer.Tick += (_, _) => FlushLogs(300);
        timer.Start();
        tree.AfterCheck += (_, e) => TreeChecked(e.Node);
        configuration.SelectedIndexChanged += (_, _) => UpdateSelection();
        operation.SelectedIndexChanged += (_, _) => { UpdateSelection(); restore.Enabled = running == null && Operation != "clean"; };
        recommended.Click += (_, _) => SelectKeys(recommendedKeys);
        all.Click += (_, _) => SelectKeys(Leaves().Select(n => Key((BuildSelection)n.Tag!)).ToHashSet(StringComparer.OrdinalIgnoreCase));
        none.Click += (_, _) => SelectKeys(new HashSet<string>());
        groupRecommended.Click += (_, _) =>
        {
            var node = tree.SelectedNode;
            if (node?.Tag is BuildSelection) node = node.Parent;
            if (node == null) { MessageBox.Show(this, "왼쪽에서 프로젝트 그룹을 선택하세요."); return; }
            var keys = Walk(node.Nodes).Where(n => n.Tag is BuildSelection)
                .Select(n => Key((BuildSelection)n.Tag!)).Where(recommendedKeys.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            SelectKeys(keys);
        };
        changed.Click += async (_, _) => await SelectChangesAsync();
        previewPlan.Click += (_, _) => ShowPlan();
        refresh.Click += (_, _) => Reload(false);
        settings.Click += (_, _) => OpenSettings();
        performance.Click += (_, _) => { using var dialog = new BuildPerformanceDialog(root); dialog.ShowDialog(this); };
        run.Click += async (_, _) => await RunAsync(false);
        retry.Click += async (_, _) => await RunAsync(true);
        cancel.Click += (_, _) => { cancel.Enabled = false; running?.Cancel(); status.Text = "중지 요청 중…"; };
        errors.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenDiagnostic(errors.Rows[e.RowIndex]); };
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F5 && running == null) { Reload(false); e.Handled = true; } };
        FormClosing += (_, e) =>
        {
            if (running != null)
            {
                e.Cancel = true;
                running.Cancel();
                status.Text = "빌드 중지 후 창을 닫아 주세요.";
            }
            else if (loader != null) SaveSelection();
        };
        Disposed += (_, _) => timer.Dispose();
        Reload(true);
        LoadHistory();
    }

    private static Button ButtonOf(string text) => new() { Text = text, AutoSize = true, Height = 30, MinimumSize = new Size(0, 30) };
    private static DataGridView Grid() => new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
    private static FlowLayoutPanel Bar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true, Margin = new Padding(0) };
        bar.Controls.AddRange(controls); return bar;
    }
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(4, 9, 4, 0) };
    private void BuildLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        var header = new Label { Text = "저장소  |  " + root, Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold) };
        layout.Controls.Add(header, 0, 0);
        var opts = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        opts.RowStyles.Add(new RowStyle(SizeType.Percent, 50)); opts.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        opts.Controls.Add(Bar(Caption("구성"), configuration, Caption("작업"), operation, stopOnError, restore), 0, 0);
        opts.Controls.Add(Bar(refresh, settings, performance, changed), 0, 1);
        layout.Controls.Add(opts, 0, 1);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = 7 };
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); left.RowStyles.Add(new RowStyle(SizeType.Absolute, 82)); left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(selectionStatus, 0, 0); left.Controls.Add(Bar(recommended, groupRecommended, all, none), 0, 1); left.Controls.Add(tree, 0, 2);
        split.Panel1.Controls.Add(left);
        results.Columns.Add("target", "빌드 대상"); results.Columns.Add("state", "상태"); results.Columns.Add("time", "시간");
        results.Columns[0].FillWeight = 55; results.Columns[1].FillWeight = 35; results.Columns[2].FillWeight = 15;
        errors.Columns.Add("level", "구분"); errors.Columns.Add("code", "코드"); errors.Columns.Add("file", "파일 / 위치"); errors.Columns.Add("message", "내용");
        errors.Columns[0].FillWeight = 15; errors.Columns[1].FillWeight = 15; errors.Columns[2].FillWeight = 40; errors.Columns[3].FillWeight = 65;
        var logPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        logPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); logPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var clear = ButtonOf("로그 지우기"); var save = ButtonOf("로그 저장"); var search = new TextBox { Width = 150, PlaceholderText = "로그 검색" }; var find = ButtonOf("찾기");
        clear.Click += (_, _) => log.Clear();
        save.Click += (_, _) => SaveLog();
        find.Click += (_, _) => { if (search.Text.Length > 0) { int start = Math.Min(log.TextLength, log.SelectionStart + log.SelectionLength); int at = log.Find(search.Text, start, RichTextBoxFinds.None); if (at < 0) log.Find(search.Text, 0, RichTextBoxFinds.None); log.Focus(); } };
        logPanel.Controls.Add(Bar(clear, save, search, find), 0, 0); logPanel.Controls.Add(log, 0, 1);
        void Tab(string title, Control content) { var tab = new TabPage(title); tab.Controls.Add(content); tabs.TabPages.Add(tab); }
        Tab("빌드 계획 / 결과", results); Tab("실시간 로그", logPanel); Tab("오류 / 경고", errors); Tab("빌드 이력", history);
        split.Panel2.Controls.Add(tabs);
        layout.Controls.Add(split, 0, 2);
        layout.Controls.Add(Bar(previewPlan, run, cancel, retry), 0, 3);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 76)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
        bottom.Controls.Add(status, 0, 0); bottom.Controls.Add(progress, 1, 0); layout.Controls.Add(bottom, 0, 4);
        Controls.Add(layout);
        Shown += (_, _) => { if (split.Width > 600) split.SplitterDistance = Math.Min(400, split.Width / 3); };
    }

    private string Configuration => configuration.SelectedItem as string ?? "";
    private string Operation => operation.SelectedItem as string ?? "";
    private static string Key(BuildSelection s) => s.AreaId + "|" + s.Path;
    private static IEnumerable<TreeNode> Walk(TreeNodeCollection nodes)
    {
        foreach (TreeNode node in nodes) { yield return node; foreach (var child in Walk(node.Nodes)) yield return child; }
    }
    private IEnumerable<TreeNode> Leaves() => Walk(tree.Nodes).Where(n => n.Tag is BuildSelection);
    private List<BuildSelection> Selected() => Leaves().Where(n => n.Checked).Select(n => (BuildSelection)n.Tag!).ToList();

    private void Reload(bool first)
    {
        if (running != null) return;
        var keys = Selected().Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var config = Configuration; var op = Operation;
        if (first)
        {
            try
            {
                var path = Path.Combine(stateDir, "selection.json");
                if (File.Exists(path) && JsonSerializer.Deserialize<SavedSelection>(File.ReadAllText(path)) is { } saved)
                {
                    keys = new HashSet<string>(saved.Keys, StringComparer.OrdinalIgnoreCase);
                    config = saved.Configuration ?? ""; op = saved.Operation ?? "";
                    restore.Checked = saved.Restore; stopOnError.Checked = saved.StopOnError; first = false;
                }
            }
            catch (Exception ex) { AppendLog("[경고] 선택 복원: " + ex.Message); }
        }
        updating = true; loader = null; tree.BeginUpdate();
        try
        {
            tree.Nodes.Clear(); recommendedKeys.Clear();
            var loaded = ProjectHealthSettingsLoader.Load(root); loaded.ValidateBuildSettings(); ProjectBuildPlanner.ValidateHierarchy(loaded);
            var prefs = loaded.Settings.BuildSettings!;
            configuration.Items.Clear(); configuration.Items.AddRange(prefs.Configurations);
            operation.Items.Clear(); operation.Items.AddRange(prefs.Operations);
            configuration.SelectedItem = prefs.Configurations.Contains(config) ? config : prefs.DefaultConfiguration;
            operation.SelectedItem = prefs.Operations.Contains(op) ? op : prefs.DefaultOperation;
            var enabled = loaded.Settings.BuildTargets.Where(t => t.Enabled).OrderBy(t => t.DisplayOrder).ToList();
            var groups = enabled.ToDictionary(t => t.Id, t => new TreeNode(t.DisplayName ?? t.Name) { ToolTipText = t.Path }, StringComparer.OrdinalIgnoreCase);
            int warnings = 0;
            foreach (var target in enabled)
            {
                var group = groups[target.Id];
                if (string.IsNullOrWhiteSpace(target.ParentId)) tree.Nodes.Add(group);
                else groups[target.ParentId].Nodes.Add(group);
                var discovered = loaded.Discover(target);
                foreach (string warning in discovered.Warnings) { warnings++; AppendLog("[경고] " + warning); }
                var preferred = ProjectBuildPlanner.Recommended(loaded, target, discovered.Paths);
                if (preferred == null) { warnings++; AppendLog("[경고] 권장 대상 없음: " + target.Id); }
                foreach (var path in discovered.Paths)
                {
                    var item = new BuildSelection(target.Id, path, target.BuildOrder);
                    bool isPreferred = string.Equals(preferred, path, StringComparison.OrdinalIgnoreCase);
                    var node = new TreeNode(Path.GetRelativePath(loaded.GetTargetDirectory(target), path) + (isPreferred ? "  [권장]" : "")) { Tag = item, ToolTipText = path };
                    group.Nodes.Add(node);
                    if (isPreferred) recommendedKeys.Add(Key(item));
                    node.Checked = first ? isPreferred && target.DefaultSelected : keys.Contains(Key(item));
                }
                if (discovered.Paths.Count == 0) group.Text += " (대상 없음)";
            }
            loader = loaded;
            foreach (TreeNode node in tree.Nodes) node.Expand();
            UpdateParents();
            status.Text = $"설정 로드 완료 | 확인 필요 {warnings}건 | {loaded.SettingsPath}";
            if (warnings > 0) tabs.SelectedIndex = 1;
        }
        catch (Exception ex) { tree.Nodes.Clear(); loader = null; AppendLog("[오류] " + ex.Message); status.Text = "설정 로드 실패: " + ex.Message; }
        finally { tree.EndUpdate(); updating = false; }
        restore.Enabled = Operation != "clean";
        UpdateSelection();
    }

    private void TreeChecked(TreeNode? node)
    {
        if (updating || node == null) return;
        updating = true;
        try
        {
            if (node.Tag is not BuildSelection)
                foreach (var child in Walk(node.Nodes).Where(n => n.Tag is BuildSelection)) child.Checked = node.Checked;
            UpdateParents();
        }
        finally { updating = false; }
        UpdateSelection();
    }
    private void UpdateParents()
    {
        foreach (var node in Walk(tree.Nodes).Reverse().Where(n => n.Tag is not BuildSelection))
        {
            var leaves = Walk(node.Nodes).Where(n => n.Tag is BuildSelection).ToArray();
            node.Checked = leaves.Length > 0 && leaves.All(n => n.Checked);
            string label = node.Text.Split("  (", StringSplitOptions.None)[0];
            node.Text = label + $"  ({leaves.Count(n => n.Checked)}/{leaves.Length})";
        }
    }
    private void SelectKeys(HashSet<string> keys)
    {
        updating = true;
        try { foreach (var n in Leaves()) n.Checked = keys.Contains(Key((BuildSelection)n.Tag!)); UpdateParents(); }
        finally { updating = false; }
        UpdateSelection();
    }
    private void UpdateSelection()
    {
        if (updating || running != null) return;
        var selected = Selected();
        selectionStatus.Text = $"빌드 대상  |  {selected.Count}개 선택";
        run.Enabled = loader != null && selected.Count > 0 && Configuration.Length > 0 && Operation.Length > 0;
        previewPlan.Enabled = run.Enabled;
        retry.Enabled = loader != null && retrySelections.Count > 0;
        cancel.Enabled = false;
        // Show selections immediately; preflight resolves verified actual plan when starting.
        results.Rows.Clear();
        foreach (var item in selected) results.Rows.Add(Path.GetRelativePath(root, item.Path), "선택됨", "");
        run.Text = Operation == "clean" ? "정리 실행" : Operation == "rebuild" ? "다시 빌드" : "빌드 실행";
    }

    private async Task SelectChangesAsync()
    {
        if (running != null || loader == null) return;
        using var source = new CancellationTokenSource();
        source.CancelAfter(TimeSpan.FromSeconds(45));
        running = source; SetBusy(true);
        try
        {
            status.Text = "Git 변경 파일과 프로젝트 참조 분석 중…";
            var current = ProjectHealthSettingsLoader.Load(root);
            var files = await DevelopmentWorkspaceService.ReadChangesAsync(root, source.Token);
            var recommendation = await Task.Run(() => DevelopmentWorkspaceService.Recommend(current, files, source.Token), source.Token);
            if (source.IsCancellationRequested) return;
            var candidates = Leaves().Where(n => n.Tag is BuildSelection item && recommendation.Areas.Contains(item.AreaId) && recommendedKeys.Contains(Key(item)))
                .Select(n => Key((BuildSelection)n.Tag!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Include directly affected discoverable projects, not only each area's preferred application.
            foreach (string project in recommendation.Projects)
            {
                var node = Leaves().Where(n => n.Tag is BuildSelection item && item.Path.Equals(project, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(n => current.GetTargetDirectory(current.GetTarget(((BuildSelection)n.Tag!).AreaId)).Length).FirstOrDefault();
                if (node?.Tag is BuildSelection direct) candidates.Add(Key(direct));
            }
            AppendLog($"[정보] Git 변경 {files.Length}개, 권장 영역 {recommendation.Areas.Count}개");
            foreach (string file in files) AppendLog("[변경] " + file);
            foreach (string note in recommendation.Notes) AppendLog("[확인] " + note);
            foreach (string area in recommendation.Areas.Where(id => !Leaves().Any(n => n.Tag is BuildSelection item && item.AreaId.Equals(id, StringComparison.OrdinalIgnoreCase) && candidates.Contains(Key(item)))))
                AppendLog("[경고] 권장 빌드 파일 없음: " + area);
            tabs.SelectedIndex = 1;
            if (candidates.Count == 0) { status.Text = "선택 가능한 변경 대상 없음 (기존 선택 유지)"; return; }
            if (MessageBox.Show(this, $"Git 작업 트리 변경 {files.Length}개 / 권장 대상 {candidates.Count}개.\n기존 선택을 권장 대상으로 변경할까요? (빌드는 실행하지 않습니다.)",
                "변경 대상 선택", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                SelectKeys(candidates);
            status.Text = $"변경 분석 완료 | 권장 {candidates.Count}개 | 상세 로그 참고";
        }
        catch (OperationCanceledException) { status.Text = "변경 분석 중단 또는 시간 초과"; }
        catch (Exception ex) { status.Text = "변경 분석 실패: " + ex.Message; AppendLog("[오류] " + ex.Message); tabs.SelectedIndex = 1; }
        finally { running = null; SetBusy(false); UpdateSelection(); }
    }

    private void ShowPlan()
    {
        try
        {
            var plan = ProjectBuildPlanner.Create(ProjectHealthSettingsLoader.Load(root), Selected(), Configuration, Operation);
            results.Rows.Clear();
            foreach (var item in plan)
                results.Rows.Add(Path.GetRelativePath(root, item.Path), item.CoveredBy == null ? "실행 예정" : "포함: " + Path.GetFileName(item.CoveredBy), "");
            status.Text = $"실행 예정 {plan.Count(p => p.CoveredBy == null)}개 | 솔루션 포함 {plan.Count(p => p.CoveredBy != null)}개";
            tabs.SelectedIndex = 0;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "빌드 계획 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private async Task RunAsync(bool retryOnly)
    {
        if (running != null || loader == null) return;
        var selected = retryOnly ? retrySelections.ToList() : Selected();
        string config = retryOnly ? retryConfig! : Configuration, op = retryOnly ? retryOperation! : Operation;
        bool allowRestore = retryOnly ? retryRestore : restore.Checked, stop = retryOnly ? retryStop : stopOnError.Checked;
        List<BuildPlanItem> plan;
        try { plan = ProjectBuildPlanner.Create(ProjectHealthSettingsLoader.Load(root), selected, config, op); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "빌드 계획 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var executable = plan.Where(p => p.CoveredBy == null).ToArray();
        if (executable.Length == 0) return;
        var preview = string.Join(Environment.NewLine, executable.Take(12).Select(p => Path.GetRelativePath(root, p.Path)));
        if (executable.Length > 12) preview += $"\n… 외 {executable.Length - 12}개 (계획 미리보기 참고)";
        if (executable.Any(p => p.Selection.AreaId.Equals("GameTool", StringComparison.OrdinalIgnoreCase)))
            preview += "\n\nGameTool 실행 파일이 빌드 출력과 같으면 Windows 파일 잠금으로 실패할 수 있습니다.";
        var preflight = OperationPreflight.Build(root, plan, config, op, allowRestore);
        if (!OperationPreflightDialog.Confirm(this, "통합 빌드", $"구성: {config} / {op} | 실행 {executable.Length}개 / 포함 생략 {plan.Count - executable.Length}개\n{preview}", preflight)) return;
        SaveSelection();
        var source = new CancellationTokenSource(); running = source; SetBusy(true);
        retrySelections.Clear(); retryConfig = config; retryOperation = op; retryRestore = allowRestore; retryStop = stop;
        lock (pendingGate) { pending.Clear(); pendingCharacters = 0; droppedPending = 0; }
        diagnosticLimitReported = false; diagnostics.Clear(); errors.Rows.Clear(); results.Rows.Clear(); log.Clear(); tabs.SelectedIndex = 1;
        var rows = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan)
        {
            int i = results.Rows.Add(Path.GetRelativePath(root, item.Path), item.CoveredBy == null ? "대기" : "포함: " + Path.GetFileName(item.CoveredBy), "");
            rows[item.Path] = results.Rows[i];
        }
        progress.Maximum = executable.Length; progress.Value = 0;
        int success = 0, failure = 0, cancelled = 0, skipped = 0;
        var total = Stopwatch.StartNew();
        bool halt = false;
        try
        {
            foreach (var item in executable)
            {
                var row = rows[item.Path];
                if (halt || source.IsCancellationRequested)
                {
                    row.Cells[1].Value = "미실행"; retrySelections.Add(item.Selection); skipped++; continue;
                }
                row.Cells[1].Value = "실행 중";
                status.Text = $"[{progress.Value + 1}/{executable.Length}] {Path.GetFileName(item.Path)} 실행 중";
                AppendLog("[시작] " + item.Path);
                var result = await ProjectBuildService.RunAsync(item.Path, config, op, allowRestore, line => EnqueueLog(item.Path, line), source.Token);
                await FlushRemainingLogsAsync();
                row.Cells[2].Value = $"{result.Seconds:F1}초";
                if (result.Error != null) AppendLog("[오류] " + result.Error);
                if (result.Success) { row.Cells[1].Value = "성공"; success++; }
                else
                {
                    row.Cells[1].Value = result.LifecycleUncertain ? "종료 확인 필요" : result.Cancelled ? "취소" : "실패";
                    if (result.Cancelled) cancelled++; else failure++;
                    retrySelections.Add(item.Selection); halt = stop || result.Cancelled || result.LifecycleUncertain;
                }
                row.Cells[1].Style.ForeColor = result.Success ? Color.DarkGreen : Color.Firebrick;
                AppendLog($"[{row.Cells[1].Value}] {Path.GetFileName(item.Path)} | 종료코드 {result.ExitCode?.ToString() ?? "-"} | {result.Seconds:F1}초");
                progress.Value++;
            }
            foreach (var item in plan.Where(p => p.CoveredBy != null))
                rows[item.Path].Cells[1].Value = $"{rows[item.CoveredBy!].Cells[1].Value} (솔루션 포함)";
            status.Text = $"성공 {success} | 실패 {failure} | 취소 {cancelled} | 미실행 {skipped} | 진단 {errors.Rows.Count}건 | {total.Elapsed.TotalSeconds:F1}초";
            AppendLog(status.Text);
            AddHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {config}/{op} | {status.Text} | {string.Join(", ", executable.Select(p => Path.GetFileName(p.Path)))}");
            tabs.SelectedIndex = failure > 0 && errors.Rows.Count > 0 ? 2 : 0;
        }
        catch (Exception ex)
        {
            status.Text = "빌드 처리 오류: " + ex.Message;
            AppendLog("[오류] " + ex.Message);
            foreach (var item in executable.Where(p => Convert.ToString(rows[p.Path].Cells[1].Value) is "대기" or "실행 중"))
            {
                rows[item.Path].Cells[1].Value = "미확인";
                if (!retrySelections.Contains(item.Selection)) retrySelections.Add(item.Selection);
            }
            tabs.SelectedIndex = 1;
        }
        finally { running = null; source.Dispose(); if (!IsDisposed && !Disposing) SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        foreach (Control c in new Control[] { tree, configuration, operation, stopOnError, refresh, recommended, all, none, settings, performance, groupRecommended, previewPlan, changed }) c.Enabled = !busy;
        restore.Enabled = !busy && Operation != "clean";
        run.Enabled = !busy && Selected().Count > 0; previewPlan.Enabled = run.Enabled; retry.Enabled = !busy && retrySelections.Count > 0; cancel.Enabled = busy;
    }

    private static readonly Regex Diagnostic = new(@"^(?:(?<file>.+?)\((?<line>\d+)(?:,\d+)?(?:,\d+,\d+)?\):\s*)?(?:[^:]+:\s*)?(?<level>error|warning|오류|경고)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<message>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static Match? MatchDiagnostic(string line)
    {
        // Oversized lines are retained in the bounded log, not parsed as compiler rows.
        if (line.Length > 8192) return null;
        try { return Diagnostic.Match(line.Trim()); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private void EnqueueLog(string path, string line)
    {
        if (line.Length > 8192) line = line[..8192] + " … [화면 표시 잘림]";
        lock (pendingGate)
        {
            int size = path.Length + line.Length;
            if (size > MaxPendingCharacters) { droppedPending++; return; }
            while (pending.Count > 0 && (pending.Count >= MaxPendingLines || pendingCharacters + size > MaxPendingCharacters))
            {
                var old = pending.Dequeue(); pendingCharacters -= old.Path.Length + old.Line.Length; droppedPending++;
            }
            pending.Enqueue((path, line)); pendingCharacters += size;
        }
    }

    private async Task FlushRemainingLogsAsync()
    {
        // Yield so resize/repaint/cancel remain responsive during final drain.
        for (int batch = 0; batch < 80; batch++)
        {
            if (IsDisposed || Disposing) return;
            FlushLogs(300);
            lock (pendingGate) if (pending.Count == 0 && droppedPending == 0) return;
            await Task.Yield();
        }
        long omitted;
        lock (pendingGate)
        {
            omitted = pending.Count + droppedPending;
            pending.Clear(); pendingCharacters = 0; droppedPending = 0;
        }
        if (omitted > 0) AppendLog($"[경고] 최종 화면 출력 {omitted:N0}줄 생략 (진단 목록 불완전)");
    }

    private void FlushLogs(int max)
    {
        if (IsDisposed || Disposing) return;
        long dropped;
        lock (pendingGate) { dropped = droppedPending; droppedPending = 0; }
        if (dropped > 0) AppendLog($"[경고] 화면 출력 {dropped:N0}줄 생략 (진단 목록 불완전)");
        var watch = Stopwatch.StartNew();
        for (int n = 0; n < max && (n == 0 || watch.ElapsedMilliseconds < 18); n++)
        {
            (string Path, string Line) entry;
            lock (pendingGate)
            {
                if (pending.Count == 0) break;
                entry = pending.Dequeue(); pendingCharacters -= entry.Path.Length + entry.Line.Length;
            }
            AppendLog(entry.Line);
            var m = MatchDiagnostic(entry.Line);
            if (m is not { Success: true }) continue;
            if (diagnostics.Count >= MaxDiagnosticRows)
            {
                if (!diagnosticLimitReported)
                {
                    diagnosticLimitReported = true;
                    AppendLog("[경고] 진단 목록 최대 3,000건 도달 (목록 불완전)");
                }
                continue;
            }
            if (!diagnostics.Add(entry.Path + "|" + entry.Line.Trim())) continue;
            var file = m.Groups["file"].Value;
            try { if (file.Length > 0 && !Path.IsPathRooted(file)) file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(entry.Path)!, file)); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException) { file = ""; }
            int i = errors.Rows.Add(m.Groups["level"].Value, m.Groups["code"].Value, file + (m.Groups["line"].Success ? ":" + m.Groups["line"].Value : ""), m.Groups["message"].Value);
            errors.Rows[i].Tag = file;
        }
    }
    private void AppendLog(string line)
    {
        if (IsDisposed || Disposing) return;
        log.SelectionStart = log.TextLength;
        var m = MatchDiagnostic(line);
        log.SelectionColor = line.StartsWith("[오류]") || line.StartsWith("[실패]") || (m is { Success: true } && (m.Groups["level"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) || m.Groups["level"].Value == "오류")) ? Color.Firebrick :
            line.StartsWith("[경고]") || m is { Success: true } ? Color.DarkGoldenrod : line.StartsWith("[성공]") ? Color.DarkGreen : log.ForeColor;
        log.AppendText(line + Environment.NewLine);
        if (log.TextLength > 1200000) { log.Select(0, log.TextLength - 900000); log.SelectedText = ""; }
        log.SelectionStart = log.TextLength; log.ScrollToCaret();
    }
    private void OpenDiagnostic(DataGridViewRow row)
    {
        if (row.Tag is not string file || !File.Exists(file)) return;
        try
        {
            // Do not shell-execute arbitrary paths printed by the build; open source in Notepad.
            var info = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
            info.ArgumentList.Add(file); Process.Start(info);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }
    private void OpenSettings()
    {
        using var dialog = new UnifiedSettingsDialog(root, "health");
        dialog.ShowDialog(this);
        Reload(false);
    }
    private void SaveLog()
    {
        using var dialog = new SaveFileDialog { Filter = "텍스트 로그|*.log|텍스트|*.txt", FileName = "UnifiedBuild.log" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(dialog.FileName, log.Text, new UTF8Encoding(true)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }
    private void SaveSelection()
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            var data = new SavedSelection { Keys = Selected().Select(Key).ToArray(), Configuration = Configuration, Operation = Operation, Restore = restore.Checked, StopOnError = stopOnError.Checked };
            string path = Path.Combine(stateDir, "selection.json"), temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data)); File.Move(temp, path, true);
        }
        catch (Exception ex) { AppendLog("[경고] 선택 저장 실패: " + ex.Message); }
    }
    private void LoadHistory()
    {
        try { var path = Path.Combine(stateDir, "history.txt"); if (File.Exists(path)) history.Items.AddRange(File.ReadAllLines(path).Cast<object>().ToArray()); }
        catch (Exception ex) { AppendLog("[경고] 이력 로드 실패: " + ex.Message); }
    }
    private void AddHistory(string summary)
    {
        try
        {
            history.Items.Insert(0, summary); while (history.Items.Count > 100) history.Items.RemoveAt(history.Items.Count - 1);
            Directory.CreateDirectory(stateDir);
            string path = Path.Combine(stateDir, "history.txt"), temp = path + ".tmp";
            File.WriteAllLines(temp, history.Items.Cast<string>()); File.Move(temp, path, true);
        }
        catch (Exception ex) { AppendLog("[경고] 이력 저장 실패: " + ex.Message); }
    }
}
