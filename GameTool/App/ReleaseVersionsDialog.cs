using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class ReleaseVersionsDialog : Form
{
    private readonly string root;
    private readonly DataGridView versions = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, MultiSelect = true, SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox report = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly TextBox label = new() { Width = 150, PlaceholderText = "수동 등록 대상명" };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill, PlaceholderText = "복구할 새 폴더의 전체 경로" };
    private readonly Button refresh = ButtonOf("새로 고침"), register = ButtonOf("기존 패키지 등록"), verify = ButtonOf("SHA-256 재검증"),
        compare = ButtonOf("선택 2개 비교"), recover = ButtonOf("새 폴더로 복구"), cancel = ButtonOf("취소");
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private CancellationTokenSource? running;
    private static Button ButtonOf(string title) => new() { Text = title, AutoSize = true, Height = 32 };
    internal ReleaseVersionsDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "배포 버전 이력 / 복구"; Size = new Size(1200, 740); MinimumSize = new Size(860, 540);
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.Controls.Add(new Label { Text = "생성된 패키지의 SHA-256 이력을 보관합니다. 복구는 원본이 남아 있을 때 새 폴더에 검증 복사만 수행합니다. 운영 서버·DB·기존 패키지는 변경하지 않습니다.", Dock = DockStyle.Fill }, 0, 0);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false };
        bar.Controls.AddRange(new Control[] { refresh, label, register, verify, compare, cancel }); layout.Controls.Add(bar, 0, 1);
        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 63)); split.RowStyles.Add(new RowStyle(SizeType.Percent, 37));
        foreach (var pair in new[] { ("time", "등록 시각"), ("target", "대상"), ("origin", "등록 방식"), ("count", "파일 수"), ("size", "MiB"), ("path", "패키지 원본 경로") }) versions.Columns.Add(pair.Item1, pair.Item2);
        versions.Columns[0].FillWeight = 24; versions.Columns[1].FillWeight = 20; versions.Columns[2].FillWeight = 24; versions.Columns[3].FillWeight = 12; versions.Columns[4].FillWeight = 12; versions.Columns[5].FillWeight = 75;
        split.Controls.Add(versions, 0, 0); split.Controls.Add(report, 0, 1); layout.Controls.Add(split, 0, 2);
        var restoreRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        restoreRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); restoreRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        restoreRow.Controls.Add(destination, 0, 0); restoreRow.Controls.Add(recover, 1, 0); layout.Controls.Add(restoreRow, 0, 3);
        layout.Controls.Add(status, 0, 4); Controls.Add(layout); ToolTheme.Apply(this);
        versions.SelectionChanged += (_, _) => UpdateButtons();
        refresh.Click += async (_, _) => await ExecuteAsync(LoadAsync);
        register.Click += async (_, _) => await RegisterAsync();
        verify.Click += async (_, _) =>
        {
            var v = Selected().SingleOrDefault(); if (v == null) return;
            await ExecuteAsync(async token => ShowDiff("현재 원본 검증", await Task.Run(() => ReleaseVersionStore.Verify(v, token), token)));
        };
        compare.Click += (_, _) =>
        {
            var pair = Selected().OrderBy(v => v.CreatedUtc).ToArray();
            if (pair.Length == 2) ShowDiff(pair[0].Target + " / " + pair[0].Id[..12] + " → " + pair[1].Target + " / " + pair[1].Id[..12] + " (저장된 이력 비교)", ReleaseVersionStore.Compare(pair[0], pair[1]));
        };
        recover.Click += async (_, _) => await RecoverAsync();
        cancel.Click += (_, _) => running?.Cancel();
        FormClosing += (_, e) => { if (running != null) { e.Cancel = true; running.Cancel(); status.Text = "취소 완료 후 닫아 주세요."; } };
        Shown += async (_, _) => await ExecuteAsync(LoadAsync);
        UpdateButtons();
    }
    private ReleaseVersionStore.Version[] Selected() => versions.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<ReleaseVersionStore.Version>().ToArray();
    private void UpdateButtons()
    {
        bool idle = running == null; int count = versions.SelectedRows.Count;
        refresh.Enabled = register.Enabled = label.Enabled = destination.Enabled = versions.Enabled = idle;
        verify.Enabled = recover.Enabled = idle && count == 1; compare.Enabled = idle && count == 2; cancel.Enabled = !idle;
    }
    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        if (running != null) return;
        running = new CancellationTokenSource(); UpdateButtons(); status.Text = "작업 중…";
        try { await action(running.Token); status.Text = "완료"; }
        catch (OperationCanceledException) { status.Text = "취소됨"; }
        catch (Exception ex) { status.Text = "작업 실패"; report.Text = IncidentAnalysisService.Redact(ex.Message); }
        finally { running.Dispose(); running = null; UpdateButtons(); }
    }
    private async Task LoadAsync(CancellationToken token)
    {
        var list = await Task.Run(() => ReleaseVersionStore.List(root, token), token);
        versions.Rows.Clear();
        foreach (var v in list.Versions)
        {
            int i = versions.Rows.Add(v.CreatedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), v.Target, v.Origin, v.Files.Length,
                (v.Files.Sum(f => (double)f.Bytes) / 1048576).ToString("N1"), v.PackagePath);
            versions.Rows[i].Tag = v;
        }
        report.Text = $"최근 {list.Versions.Length}건 표시 · 이력은 패키지의 위치와 해시이며 자체 백업이 아닙니다.\r\n" + string.Join(Environment.NewLine, list.Notes);
    }
    private void ShowDiff(string heading, ReleaseVersionStore.Difference diff)
    {
        report.Text = heading + Environment.NewLine + (diff.Matches ? "일치 (SHA-256/구성 기준)" : diff.ToString()) + Environment.NewLine
            + string.Join(Environment.NewLine, diff.Details) + Environment.NewLine + "상세는 최대 100개 · 운영 배포 적합성/서명 검증 및 실행 상태는 별도입니다.";
    }
    private async Task RegisterAsync()
    {
        string name = label.Text.Trim();
        if (name.Length == 0 || name.Length > 80) { MessageBox.Show(this, "대상 이름(1~80자)을 입력하세요."); return; }
        using var picker = new FolderBrowserDialog { Description = "완성된 기존 패키지 폴더 선택", ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string path = picker.SelectedPath;
        if (MessageBox.Show(this, path + "\n수동 등록은 현재 바이트의 기준 해시만 생성합니다. 서명/실행/기존 배포 검증을 대신하지 않습니다.", "수동 등록", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        await ExecuteAsync(async token =>
        {
            var v = await Task.Run(() => ReleaseVersionStore.Register(root, path, name, "수동 등록", token), token);
            await LoadAsync(token); report.AppendText("\r\n등록: " + v.Id);
        });
    }
    private async Task RecoverAsync()
    {
        var v = Selected().SingleOrDefault(); if (v == null) return;
        string dest = destination.Text.Trim();
        try { ReleaseVersionStore.ValidateRecoveryPath(root, v, dest); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "복구 경로 확인"); return; }
        if (MessageBox.Show(this, $"원본: {v.PackagePath}\n새 폴더: {dest}\n\n원본과 기존 배포는 변경하지 않습니다. Config 등에 포함된 민감정보도 복사될 수 있습니다. 운영 전 별도 배포 확인이 필요합니다.", "이전 버전 복구", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        await ExecuteAsync(async token =>
        {
            string result = await Task.Run(() => ReleaseVersionStore.Recover(root, v, dest, token), token);
            await LoadAsync(CancellationToken.None); report.AppendText("\r\n" + result);
        });
    }
}
