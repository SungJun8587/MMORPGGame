using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class UnifiedSettingsDialog : Form
{
    private readonly string root;
    private readonly ComboBox files = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox history = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox editor = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsTab = true, AcceptsReturn = true, Font = new Font("Consolas", 10) };
    private readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button save = ButtonOf("검증 후 저장"), validate = ButtonOf("검증"), restore = ButtonOf("백업 미리보기"), reload = ButtonOf("다시 읽기"), diff = ButtonOf("변경 항목"), pretty = ButtonOf("JSON 정렬");
    private UnifiedSettingsService.Entry? current;
    private byte[]? original, staged;
    private bool loading, dirty;
    private static Button ButtonOf(string text) => new() { Text = text, AutoSize = true, Height = 32 };

    internal UnifiedSettingsDialog(string repositoryRoot, string? initialKind = null)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "통합 설정 관리"; Size = new Size(1110, 760); MinimumSize = new Size(790, 520);
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), RowCount = 6, ColumnCount = 1 };
        foreach (int h in new[] { 32, 36, 42 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        layout.Controls.Add(new Label { Text = "원본 Config 전용 · 서버/원격 조회 전용 · 설정과 백업에는 비밀 값이 포함될 수 있습니다", Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(files, 0, 1);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true };
        var client = ButtonOf("클라이언트 전용 편집기");
        buttons.Controls.AddRange(new Control[] { reload, pretty, validate, diff, save, client });
        layout.Controls.Add(buttons, 0, 2); layout.Controls.Add(editor, 0, 3);
        var backups = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        backups.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78)); backups.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); backups.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        backups.Controls.Add(new Label { Text = "변경 이력", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        backups.Controls.Add(history, 1, 0); backups.Controls.Add(restore, 2, 0);
        layout.Controls.Add(backups, 0, 4); layout.Controls.Add(status, 0, 5); Controls.Add(layout);
        files.Items.AddRange(UnifiedSettingsService.Entries(root).Cast<object>().ToArray());
        files.SelectedIndexChanged += (_, _) =>
        {
            if (loading) return;
            if (!CanDiscard()) { loading = true; files.SelectedItem = current; loading = false; return; }
            ReadSelected();
        };
        editor.TextChanged += (_, _) => { if (!loading && current?.Editable == true) { dirty = true; staged = null; status.Text = "저장되지 않은 변경 · 검증 필요"; UpdateButtons(); } };
        reload.Click += (_, _) => { if (CanDiscard()) ReadSelected(); };
        pretty.Click += (_, _) => FormatEditor();
        validate.Click += (_, _) => Check();
        diff.Click += (_, _) => ShowChanges();
        save.Click += (_, _) => Save();
        restore.Click += (_, _) => StageBackup();
        history.SelectedIndexChanged += (_, _) => UpdateButtons();
        client.Click += (_, _) =>
        {
            if (!CanDiscard()) return;
            try { using var dialog = new ClientSettingsDialog(root); dialog.ShowDialog(this); ReadSelected(); }
            catch (Exception ex) { Error(ex); }
        };
        FormClosing += (_, e) => { if (!CanDiscard()) e.Cancel = true; };
        ToolTheme.Apply(this);
        if (files.Items.Count > 0) files.SelectedIndex = Math.Max(0, files.Items.Cast<UnifiedSettingsService.Entry>().ToList().FindIndex(x => x.Kind == initialKind));
    }

    private bool CanDiscard() => !dirty || MessageBox.Show(this, "저장하지 않은 변경 사항을 버리시겠습니까?", "설정 변경", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
    private void Error(Exception ex) => MessageBox.Show(this, IncidentAnalysisService.Redact(ex.Message), "설정 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    private void UpdateButtons()
    {
        validate.Enabled = pretty.Enabled = original != null;
        save.Enabled = diff.Enabled = original != null && dirty && current?.Editable == true;
        restore.Enabled = original != null && current?.Editable == true && history.SelectedItem != null;
    }
    private void ReadSelected()
    {
        current = files.SelectedItem as UnifiedSettingsService.Entry; original = staged = null; dirty = false;
        loading = true;
        try
        {
            editor.Clear(); history.Items.Clear(); editor.ReadOnly = true;
            if (current == null) return;
            string path = UnifiedSettingsService.PathFor(root, current);
            original = UnifiedSettingsService.Read(path);
            editor.Text = UnifiedSettingsService.Preview(original, out bool formatted);
            editor.SelectionStart = 0; editor.ScrollToCaret();
            editor.ReadOnly = !current.Editable;
            status.Text = (current.Editable ? "편집 가능" : "조회 전용 · JSON 구문 검사만") + " | " + path + " | SHA256 " + UnifiedSettingsService.Hash(original)[..12];
            if (!formatted) status.Text += " | JSON 자동 정렬 불가 · 원문 표시";
            if (current.Editable) LoadHistory();
        }
        catch (Exception ex) { original = null; status.Text = IncidentAnalysisService.Redact(ex.Message); }
        finally { loading = false; UpdateButtons(); }
    }
    private void LoadHistory()
    {
        history.Items.Clear();
        if (current == null) return;
        string folder = UnifiedSettingsService.BackupFolder(root, current);
        if (Directory.Exists(folder))
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.json").Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0).OrderByDescending(f => f.LastWriteTimeUtc).Take(100))
                history.Items.Add(new BackupItem(f.FullName, f.LastWriteTime));
        if (history.Items.Count > 0) history.SelectedIndex = 0;
    }
    private sealed record BackupItem(string Path, DateTime Time)
    {
        public override string ToString() => Time.ToString("yyyy-MM-dd HH:mm:ss") + " | " + System.IO.Path.GetFileName(Path);
    }
    private void FormatEditor()
    {
        if (original == null) return;
        if (!UnifiedSettingsService.TryPrettyJson(editor.Text, out string formatted))
        {
            status.Text = "JSON 정렬 불가 · 구문/중복 속성/크기 제한을 확인하세요 (원문 유지)";
            return;
        }
        // Formatting the preview must not turn an unchanged file into an edit
        // or discard the exact bytes of a staged backup.
        int caret = editor.SelectionStart;
        loading = true;
        try
        {
            if (!string.Equals(editor.Text, formatted, StringComparison.Ordinal))
                editor.Text = formatted;
            editor.SelectionStart = Math.Min(caret, editor.TextLength);
            editor.SelectionLength = 0;
            editor.ScrollToCaret();
        }
        finally { loading = false; UpdateButtons(); }
        status.Text = dirty ? "JSON 정렬 완료 · 저장되지 않은 변경" : "JSON 정렬 완료 · 원본 파일 변경 없음";
    }

    private byte[] Candidate()
    {
        if (staged != null) return staged;
        if (!dirty) return original!;
        var bytes = new UTF8Encoding(false, true).GetBytes(editor.Text);
        return original!.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? new byte[] { 239, 187, 191 }.Concat(bytes).ToArray() : bytes;
    }
    private bool Check()
    {
        if (current == null || original == null) return false;
        try { UnifiedSettingsService.Validate(root, current, Candidate()); status.Text = current.Kind == "syntax" ? "JSON 구문 통과 (서버 실행 가능 여부는 미검증)" : "설정 검증 통과 (실제 실행은 미검증)"; return true; }
        catch (Exception ex) { status.Text = "검증 실패"; Error(ex); return false; }
    }
    private void StageBackup()
    {
        if (current == null || history.SelectedItem is not BackupItem item || !CanDiscard()) return;
        try
        {
            byte[] bytes = UnifiedSettingsService.Read(item.Path);
            UnifiedSettingsService.Validate(root, current, bytes);
            loading = true; editor.Text = UnifiedSettingsService.Preview(bytes, out _); staged = bytes; dirty = true;
            editor.SelectionStart = 0; editor.ScrollToCaret();
            status.Text = "백업 미리보기 · 저장 버튼을 눌러야 복원됩니다.";
        }
        catch (Exception ex) { Error(ex); }
        finally { loading = false; UpdateButtons(); }
    }
    private string ChangeSummary()
    {
        try
        {
            var changes = UnifiedSettingsService.Changes(original!, Candidate());
            return changes.Length == 0 ? "구조 변경 없음 (서식/바이트 변경 가능)" : string.Join(Environment.NewLine, changes.Take(40)) + (changes.Length > 40 ? "\n… 추가 항목 있음" : "");
        }
        catch { return "원본 JSON이 잘못되어 구조 비교할 수 없습니다. 저장 시 원본 바이트 백업을 생성합니다."; }
    }
    private void ShowChanges()
    {
        if (Check()) MessageBox.Show(this, ChangeSummary(), "변경 속성 경로 (값 제외)", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    private void Save()
    {
        if (!Check() || current == null || original == null || !dirty) return;
        if (MessageBox.Show(this, ChangeSummary() + "\n\n원본을 백업하고 설정을 저장할까요? 백업에는 원본 설정 값이 포함됩니다. 실행 중인 프로그램에는 자동 적용되지 않습니다.", "설정 저장 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            UnifiedSettingsService.Save(root, current, original, Candidate());
            ReadSelected();
            status.Text = "저장 완료 · 이전 바이트 백업 생성 · 필요한 프로그램에서 설정을 다시 읽으세요.";
        }
        catch (Exception ex) { Error(ex); }
    }
}
