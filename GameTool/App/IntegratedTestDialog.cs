using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GameTest discovery and explicit, sequential execution; no deployment or server start.</summary>
internal sealed class IntegratedTestDialog : Form
{
    private readonly string root, stateDir;
    private readonly ListView targets = new() { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, GridLines = true };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly ListBox history = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true };
    private readonly ComboBox config = new() { Width = 100, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox stop = new() { Text = "실패 시 중단", Checked = true, AutoSize = true, Margin = new Padding(8, 8, 3, 0) };
    private readonly CheckBox restore = new() { Text = "NuGet 복원 허용", Checked = true, AutoSize = true, Margin = new Padding(8, 8, 3, 0) };
    private readonly Button refresh = MakeButton("새로 고침"), select = MakeButton("테스트 전체 선택"), clear = MakeButton("선택 해제"),
        run = MakeButton("선택 실행"), retry = MakeButton("실패·미실행 재실행"), cancel = MakeButton("중지");
    private readonly Label summary = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill, Maximum = 1 };
    private readonly BatchedExecutionOutput output;
    private CancellationTokenSource? active;
    private readonly HashSet<string> retryPaths = new(StringComparer.OrdinalIgnoreCase);
    private string retryConfiguration = "Release";
    private bool retryRestore, retryStop;
    private bool updating;

    internal IntegratedTestDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        stateDir = DevelopmentWorkspaceService.StateDirectory(root, "IntegratedTest");
        Text = "통합 테스트 센터";
        Size = new Size(1100, 720); MinimumSize = new Size(780, 490); StartPosition = FormStartPosition.CenterParent;
        config.Items.AddRange(new object[] { "Release", "Debug" }); config.SelectedIndex = 0;
        targets.Columns.Add("프로젝트", 430); targets.Columns.Add("실행 방식", 110);
        targets.Columns.Add("상태", 170); targets.Columns.Add("소요 시간", 100); targets.Columns.Add("설명", 310);
        output = new BatchedExecutionOutput(log);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 80)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = true };
        options.Controls.AddRange(new Control[] { new Label { Text = "구성", AutoSize = true, Margin = new Padding(3, 8, 3, 0) }, config, stop, restore, refresh, select, clear });
        layout.Controls.Add(options, 0, 0);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(targets);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var logPage = new TabPage("실시간 출력"); logPage.Controls.Add(log);
        var historyPage = new TabPage("실행 이력"); historyPage.Controls.Add(history);
        tabs.TabPages.Add(logPage); tabs.TabPages.Add(historyPage);
        split.Panel2.Controls.Add(tabs); layout.Controls.Add(split, 0, 1);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true };
        buttons.Controls.AddRange(new Control[] { run, cancel, retry }); layout.Controls.Add(buttons, 0, 2);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 78)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        bottom.Controls.Add(summary, 0, 0); bottom.Controls.Add(progress, 1, 0); layout.Controls.Add(bottom, 0, 3);
        Controls.Add(layout); ToolTheme.Apply(this);
        Shown += (_, _) => { if (split.Height > 260) split.SplitterDistance = split.Height / 2; };
        targets.ItemCheck += (_, e) =>
        {
            if (targets.Items[e.Index].Tag is DevelopmentWorkspaceService.TestTarget t && t.Kind == "unknown") e.NewValue = CheckState.Unchecked;
        };
        targets.ItemChecked += (_, _) => { if (!updating && active == null) SetBusy(false); };
        refresh.Click += (_, _) => Reload();
        select.Click += (_, _) => { foreach (ListViewItem row in targets.Items) row.Checked = row.Tag is DevelopmentWorkspaceService.TestTarget t && t.Kind == "test"; };
        clear.Click += (_, _) => { foreach (ListViewItem row in targets.Items) row.Checked = false; };
        run.Click += async (_, _) => await ExecuteAsync(false);
        retry.Click += async (_, _) => await ExecuteAsync(true);
        cancel.Click += (_, _) => { cancel.Enabled = false; active?.Cancel(); summary.Text = "중지 요청 중…"; };
        FormClosing += (_, e) => { if (active != null) { e.Cancel = true; active.Cancel(); } };
        FormClosed += (_, _) => output.Dispose();
        Reload();
        try { var file = Path.Combine(stateDir, "history.txt"); if (File.Exists(file)) history.Items.AddRange(File.ReadAllLines(file).Cast<object>().ToArray()); }
        catch (Exception ex) { output.Enqueue("[경고] 이력 읽기 실패: " + ex.Message); }
    }

    private static Button MakeButton(string text) => new() { Text = text, AutoSize = true, Height = 30, MinimumSize = new Size(0, 30) };

    private void Reload()
    {
        if (active != null) return;
        updating = true;
        targets.BeginUpdate();
        try
        {
            targets.Items.Clear();
            foreach (var target in DevelopmentWorkspaceService.DiscoverTests(root))
            {
                var row = new ListViewItem(Path.GetRelativePath(root, target.Path)) { Tag = target };
                row.SubItems.Add(target.Kind == "unknown" ? "미확인" : "dotnet " + target.Kind);
                row.SubItems.Add("대기"); row.SubItems.Add(""); row.SubItems.Add(target.Detail);
                targets.Items.Add(row);
                row.Checked = false;
            }
            summary.Text = $"GameTest 프로젝트 {targets.Items.Count}개 | 실행할 대상을 선택하세요.";
        }
        catch (Exception ex) { summary.Text = ex.Message; output.Enqueue("[확인] " + ex.Message); }
        finally { updating = false; targets.EndUpdate(); SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        foreach (Control c in new Control[] { targets, refresh, select, clear, config, stop, restore }) c.Enabled = !busy;
        run.Enabled = !busy && targets.CheckedItems.Count > 0;
        retry.Enabled = !busy && retryPaths.Count > 0;
        cancel.Enabled = busy;
    }

    private async Task ExecuteAsync(bool retryOnly)
    {
        if (active != null) return;
        var rows = targets.Items.Cast<ListViewItem>().Where(r => r.Tag is DevelopmentWorkspaceService.TestTarget t &&
            (retryOnly ? retryPaths.Contains(t.Path) : r.Checked)).ToArray();
        if (rows.Length == 0) { summary.Text = "실행 가능한 대상 없음. 새로 고침 후 선택하세요."; return; }
        string configuration = retryOnly ? retryConfiguration : (string)config.SelectedItem!;
        bool allowRestore = retryOnly ? retryRestore : restore.Checked, haltOnFailure = retryOnly ? retryStop : stop.Checked;
        DevelopmentWorkspaceService.TestTarget[] current;
        try { current = DevelopmentWorkspaceService.DiscoverTests(root); }
        catch (Exception ex) { summary.Text = ex.Message; return; }
        var found = current.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var old = (DevelopmentWorkspaceService.TestTarget)row.Tag!;
            if (!found.TryGetValue(old.Path, out var latest) || latest.Kind != old.Kind || old.Kind == "unknown")
            { summary.Text = "테스트 대상 변경됨. 새로 고침하세요: " + old.Path; return; }
        }
        int consoles = rows.Count(r => ((DevelopmentWorkspaceService.TestTarget)r.Tag!).Kind == "run");
        if (MessageBox.Show(this, $"선택한 {rows.Length}개 프로젝트를 {configuration} 구성으로 순차 실행합니다.\n콘솔 실행 후보 {consoles}개: 자체 테스트 코드가 외부 리소스에 접근할 수 있습니다.\n실행하시겠습니까?",
            "테스트 실행 확인", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        using var cts = new CancellationTokenSource(); active = cts; SetBusy(true);
        retryPaths.Clear(); retryConfiguration = configuration; retryRestore = allowRestore; retryStop = haltOnFailure;
        output.Reset(); log.Clear();
        int ok = 0, fail = 0, canceled = 0, skipped = 0;
        bool halt = false;
        progress.Maximum = rows.Length; progress.Value = 0;
        var total = Stopwatch.StartNew();
        try
        {
            foreach (var row in rows)
            {
                var target = (DevelopmentWorkspaceService.TestTarget)row.Tag!;
                if (halt || cts.IsCancellationRequested)
                { row.SubItems[2].Text = "미실행"; row.SubItems[3].Text = ""; retryPaths.Add(target.Path); skipped++; progress.Value++; continue; }
                row.SubItems[2].Text = "실행 중"; row.SubItems[3].Text = "";
                summary.Text = Path.GetFileName(target.Path) + " 실행 중";
                var watch = Stopwatch.StartNew();
                var args = target.Kind == "test"
                    ? new List<string> { "test", target.Path, "--configuration", configuration, "--nologo" }
                    : new List<string> { "run", "--project", target.Path, "--configuration", configuration };
                if (!allowRestore) args.Add("--no-restore");
                try
                {
                    output.Enqueue("[시작] " + target.Path);
                    int code = await ToolProcessRunner.RunAsync("dotnet", args, Path.GetDirectoryName(target.Path)!, output.Enqueue, cts.Token);
                    row.SubItems[2].Text = "종료 코드 " + code;
                    if (code == 0) { ok++; row.ForeColor = Color.DarkGreen; }
                    else { fail++; row.ForeColor = Color.Firebrick; retryPaths.Add(target.Path); halt = haltOnFailure; }
                }
                catch (OperationCanceledException) { canceled++; row.SubItems[2].Text = "취소"; retryPaths.Add(target.Path); halt = true; }
                catch (Exception ex) { fail++; row.SubItems[2].Text = ex is ProcessLifecycleException ? "종료 확인 필요" : "실행 오류"; retryPaths.Add(target.Path); halt = haltOnFailure || ex is ProcessLifecycleException; output.Enqueue("[오류] " + ex.Message); }
                row.SubItems[3].Text = $"{watch.Elapsed.TotalSeconds:F1}초"; progress.Value++;
            }
            summary.Text = $"정상 종료 {ok} | 실패 {fail} | 취소 {canceled} | 미실행 {skipped} | {total.Elapsed.TotalSeconds:F1}초 (테스트 수는 로그 확인)";
            output.Enqueue(summary.Text);
            await output.FlushRemainingAsync();
            SaveHistory($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {configuration} | {summary.Text} | {string.Join(", ", rows.Select(r => r.Text))}");
        }
        finally { active = null; if (!IsDisposed && !Disposing) SetBusy(false); }
    }

    private void SaveHistory(string line)
    {
        try
        {
            history.Items.Insert(0, line);
            while (history.Items.Count > 100) history.Items.RemoveAt(history.Items.Count - 1);
            Directory.CreateDirectory(stateDir);
            string file = Path.Combine(stateDir, "history.txt"), temporary = file + ".tmp";
            File.WriteAllLines(temporary, history.Items.Cast<string>()); File.Move(temporary, file, true);
        }
        catch (Exception ex) { output.Enqueue("[경고] 이력 저장 실패: " + ex.Message); }
    }
}
