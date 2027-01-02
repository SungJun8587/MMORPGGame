using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Core.Util;

namespace Game.Tool;

internal sealed class UnifiedLogDialog : Form
{
    private readonly string root;
    private readonly ComboBox target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ComboBox version = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 155 };
    private readonly TextBox configPath = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox json = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsTab = true, Font = new Font("Consolas", 11) };
    private readonly TextBox location = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 50, AutoEllipsis = true, Padding = new Padding(8) };
    private readonly ListView files = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = true, HideSelection = false };
    private readonly TextBox tail = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly CheckBox frameFolder = new() { Text = "프레임 폴더", AutoSize = true };
    private readonly CheckBox fallback = new() { Text = "대체 경로 조회", AutoSize = true };
    private JsonObject? document;
    private byte[]? original;
    private string? file, role, app, executable;
    private string? scannedRoot, lastQuarantineRoot;
    private LogSettings? scannedSettings;
    private bool busy, dirty, switching;

    internal UnifiedLogDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "통합 로그 관리"; Size = new Size(1120, 820); MinimumSize = new Size(820, 620); StartPosition = FormStartPosition.CenterParent;
        target.Items.AddRange(new object[] { "GameServer", "AccountServer", "GatewayServer", "ZoneServer", "PatchServer", "GameViewer", "GameViewer.Direct", "GameTool" });
        version.Items.AddRange(new object[] { "원본 (Release 기준)", "원본 (Debug 기준)", "Release 실행 설정", "Debug 실행 설정" });
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8, 4, 8, 0), WrapContents = false };
        header.Controls.AddRange(new Control[] { new Label { Text = "대상", AutoSize = true, Margin = new Padding(4, 8, 4, 0) }, target,
            new Label { Text = "설정 위치", AutoSize = true, Margin = new Padding(12, 8, 4, 0) }, version });
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var settings = new TabPage("로그 설정");
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(12) };
        foreach (int h in new[] { 22, 30, 42, 30, 24 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.Controls.Add(new Label { Text = "설정 파일", AutoSize = true }, 0, 0);
        layout.Controls.Add(configPath, 0, 1);
        layout.Controls.Add(Buttons(("폴더 선택", Browse), ("경로 검사", TestPath), ("폴더 열기", OpenFolder)), 0, 2);
        layout.Controls.Add(location, 0, 3);
        layout.Controls.Add(new Label { Text = "Logging 항목만 편집 (서버별 항목은 공통값 상속)", AutoSize = true }, 0, 4);
        layout.Controls.Add(json, 0, 5);
        layout.Controls.Add(Buttons(("정렬 / 검증", Format), ("전체 JSON 미리보기", Preview), ("원본 다시 읽기", () => { if (ConfirmDiscard()) Reload(); }), ("백업 불러오기", LoadBackup), ("백업 후 저장", Save)), 0, 6);
        settings.Controls.Add(layout);
        var logs = new TabPage("로그 조회 · 저장소");
        files.Columns.Add("파일", 300); files.Columns.Add("수정 시각", 155); files.Columns.Add("크기 (KB)", 95); files.Columns.Add("정리 후보", 90); files.Columns.Add("전체 경로", 560);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = new Size(900, 560), SplitterDistance = 280 };
        split.Panel1.Controls.Add(files); split.Panel2.Controls.Add(tail);
        var actions = Buttons(("실시간 모니터링", () => { using var dialog = new LiveLogDialog(root); dialog.ShowDialog(this); }), ("다중 로그 / 장애 분석", () => { using var dialog = new MultiLogDialog(root); dialog.ShowDialog(this); }), ("목록 갱신", () => _ = RefreshFiles()), ("선택 로그 읽기", ReadSelected), ("선택 로그 ZIP 보관", ArchiveSelected), ("선택 후보 격리", Quarantine), ("격리 폴더 열기", OpenQuarantine), ("격리 로그 복원", RestoreQuarantine), ("격리 로그 영구 삭제", DeleteQuarantine), ("과거 로그 검색", SearchHistory));
        actions.Controls.Add(fallback); actions.Controls.Add(frameFolder); actions.Dock = DockStyle.Top; actions.Height = 45;
        logs.Controls.Add(split); logs.Controls.Add(actions);
        tabs.TabPages.Add(settings); tabs.TabPages.Add(logs);
        Controls.Add(tabs); Controls.Add(header); Controls.Add(status);
        target.SelectedIndex = 0; version.SelectedIndex = 0;
        target.SelectedIndexChanged += (_, _) => ChangeTarget();
        version.SelectedIndexChanged += (_, _) => ChangeTarget();
        json.TextChanged += (_, _) => { if (!switching) { dirty = true; scannedRoot = null; lastQuarantineRoot = null; files.Items.Clear(); } };
        frameFolder.CheckedChanged += (_, _) => { scannedRoot = null; lastQuarantineRoot = null; files.Items.Clear(); };
        fallback.CheckedChanged += (_, _) => { scannedRoot = null; lastQuarantineRoot = null; files.Items.Clear(); };
        FormClosing += (_, e) => { if (busy || !ConfirmDiscard()) e.Cancel = true; };
        StudioTheme.Apply(this); Reload();
    }
    private FlowLayoutPanel Buttons(params (string Text, Action Action)[] entries)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
        foreach (var item in entries)
        {
            var b = new Button { Text = item.Text, AutoSize = true, Height = 32 };
            b.Click += (_, _) => Safe(item.Action); panel.Controls.Add(b);
        }
        return panel;
    }
    private void Safe(Action action)
    {
        if (busy) return;
        try { action(); } catch (Exception ex) { status.Text = ex.Message; MessageBox.Show(this, ex.Message, "로그 관리"); }
    }
    private bool ConfirmDiscard() => !dirty || MessageBox.Show(this, "저장하지 않은 변경을 취소하시겠습니까?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    private int previousTarget, previousVersion;
    private void ChangeTarget()
    {
        if (switching) return;
        if (busy || !ConfirmDiscard())
        {
            switching = true; target.SelectedIndex = previousTarget; version.SelectedIndex = previousVersion; switching = false; return;
        }
        Safe(Reload);
    }
    private static string Key(JsonObject obj, string name) => obj.Select(x => x.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
    private JsonObject Section(JsonObject obj) => role == null ? obj : obj[Key(obj, role)] as JsonObject ?? throw new InvalidDataException("서버 설정 섹션 없음: " + role);
    private void Reload()
    {
        switching = true;
        document = null; original = null; file = null; scannedRoot = null; lastQuarantineRoot = null; files.Items.Clear(); tail.Clear();
        try
        {
            string name = target.Text;
            app = name.StartsWith("GameViewer", StringComparison.Ordinal) ? "GameViewer" : name == "GameTool" ? "GameTool" : "GameServer";
            role = app == "GameServer" && name != app ? name : null;
            string build = version.SelectedIndex % 2 == 0 ? "Release" : "Debug";
            executable = role == "PatchServer" ? Path.Combine(root, app, "PatchServer", "bin", build) : Path.Combine(root, app, "Bin", build);
            string filename = app == "GameServer" ? "ServerDefaults.json" : name + ".json";
            file = Path.Combine(version.SelectedIndex < 2 ? Path.Combine(root, app) : executable, "Config", filename);
            configPath.Text = file;
            LogStorageService.CheckNoLinks(Path.GetDirectoryName(file)!);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("연결 설정 파일은 편집할 수 없습니다.");
            original = File.ReadAllBytes(file);
            document = ClientSettingsStore.Parse(original);
            var section = Section(document);
            json.Text = (section[Key(section, "Logging")] ?? new JsonObject()).ToJsonString(ClientSettingsStore.Pretty);
            UpdateLocation();
            status.Text = "원본 저장 후 다시 빌드하거나 실행 설정을 직접 선택하세요. 실행 중인 프로그램은 재시작 필요.";
        }
        catch (Exception ex) { document = null; json.Clear(); location.Clear(); status.Text = "설정 로드 실패: " + ex.Message; }
        finally { dirty = false; previousTarget = target.SelectedIndex; previousVersion = version.SelectedIndex; switching = false; }
    }
    private (JsonObject Edited, LogSettings Settings) Draft()
    {
        if (document == null) throw new InvalidOperationException("설정 파일을 먼저 로드하세요.");
        var edited = (JsonObject)document.DeepClone();
        var section = Section(edited);
        var value = ClientSettingsStore.Parse(json.Text);
        section[Key(section, "Logging")] = value;
        using var doc = JsonDocument.Parse(edited.ToJsonString());
        var defaults = new LogSettings { Directory = app == "GameViewer" ? UnifiedLogPaths.LegacyFrame :
            app == "GameTool" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MMORPGGame", "GameTool", "Logs") : "Logs/GameServer" };
        var common = LogSettings.Read(doc.RootElement, defaults);
        LogSettings effective = common;
        if (app == "GameServer")
            foreach (string r in new[] { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" })
                if (UnifiedLogPaths.TryProperty(doc.RootElement, r, out var local))
                {
                    var s = LogSettings.Read(local, common);
                    ValidatePaths(s); if (r == role) effective = s;
                }
        if (app == "GameViewer")
        {
            foreach (string key in new[] { "FrameEnabled", "NetworkEnabled", "CrashEnabled" })
                if (value[Key(value, key)] is JsonNode n) _ = n.GetValue<bool>();
            foreach (string key in new[] { "FrameMaxFileSizeMB", "FrameRetentionDays", "FrameMaxTotalSizeMB" })
                if (value[Key(value, key)] is JsonNode limit && limit.GetValue<int>() < 0)
                    throw new InvalidOperationException(key + " 값은 0 이상이어야 합니다.");
            if (value[Key(value, "FrameDirectory")] is JsonNode f)
                _ = LogPathResolver.Resolve(f.GetValue<string>(), LogPathResolver.Resolve(effective.Directory, executable));
        }
        ValidatePaths(effective);
        return (edited, effective);
    }
    private void ValidatePaths(LogSettings s)
    {
        if (!string.IsNullOrWhiteSpace(s.Directory)) _ = LogPathResolver.Resolve(s.Directory, executable);
        if (!string.IsNullOrWhiteSpace(s.FallbackDirectory)) _ = LogPathResolver.Resolve(s.FallbackDirectory, executable);
    }
    private string Folder(LogSettings s, bool alternate = false) => LogPathResolver.Resolve(alternate ? s.FallbackDirectory ?? throw new InvalidOperationException("대체 경로 미설정") : s.Directory, executable);
    private void UpdateLocation() => location.Text = Folder(Draft().Settings);
    private void Format() { var draft = Draft(); json.Text = ClientSettingsStore.Parse(json.Text).ToJsonString(ClientSettingsStore.Pretty); location.Text = Folder(draft.Settings); status.Text = "JSON 검증 완료"; }
    private void Preview()
    {
        using var dialog = new Form { Text = "전체 JSON 미리보기", Size = new Size(850, 650), StartPosition = FormStartPosition.CenterParent };
        dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
            WordWrap = false, Font = new Font("Consolas", 11), Text = Draft().Edited.ToJsonString(ClientSettingsStore.Pretty) });
        StudioTheme.Apply(dialog); dialog.ShowDialog(this);
    }
    private void LoadBackup()
    {
        if (file == null || document == null) throw new InvalidOperationException("설정을 먼저 로드하세요.");
        using var picker = new OpenFileDialog { InitialDirectory = Path.GetDirectoryName(file), Filter = "설정 백업 (*.bak)|*.bak", CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (!Path.GetFileName(picker.FileName).StartsWith(Path.GetFileName(file) + ".", StringComparison.OrdinalIgnoreCase))
            throw new IOException("선택한 설정 파일의 백업만 복원할 수 있습니다.");
        var section = Section(ClientSettingsStore.Parse(File.ReadAllBytes(picker.FileName)));
        if (!ConfirmDiscard()) return;
        json.Text = (section[Key(section, "Logging")] ?? new JsonObject()).ToJsonString(ClientSettingsStore.Pretty);
        UpdateLocation(); status.Text = "백업 Logging 항목 로드 완료. 확인 후 저장하세요.";
    }
    private void Browse()
    {
        using var picker = new FolderBrowserDialog();
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var edit = ClientSettingsStore.Parse(json.Text); edit[Key(edit, "Directory")] = picker.SelectedPath;
        json.Text = edit.ToJsonString(ClientSettingsStore.Pretty); UpdateLocation();
    }
    private string SelectedFolder(LogSettings settings)
    {
        string dir = Folder(settings, fallback.Checked);
        if (!frameFolder.Checked) return dir;
        if (app != "GameViewer") throw new InvalidOperationException("GameViewer 설정을 선택하세요.");
        var section = ClientSettingsStore.Parse(json.Text);
        return fallback.Checked ? Path.Combine(dir, "Frame") :
            LogPathResolver.Resolve(section[Key(section, "FrameDirectory")]?.GetValue<string>() ?? "Frame", dir);
    }
    private void TestPath()
    {
        string dir = SelectedFolder(Draft().Settings);
        LogStorageService.CheckNoLinks(dir); Directory.CreateDirectory(dir);
        string probe = Path.Combine(dir, ".lg09-probe-" + Guid.NewGuid().ToString("N"));
        using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose)) stream.WriteByte(1);
        status.Text = "쓰기 권한 검사 성공: " + dir; location.Text = dir;
    }
    private void OpenFolder() => OpenDirectory(SelectedFolder(Draft().Settings));
    private static void OpenDirectory(string dir)
    {
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }
    private void OpenQuarantine() => OpenDirectory(Path.Combine(scannedRoot ?? lastQuarantineRoot ?? SelectedFolder(Draft().Settings), "_LG09_Quarantine"));
    private void RestoreQuarantine()
    {
        string directory = scannedRoot ?? lastQuarantineRoot ?? SelectedFolder(Draft().Settings);
        string quarantine = Path.Combine(directory, "_LG09_Quarantine");
        LogStorageService.CheckNoLinks(quarantine);
        if (!Directory.Exists(quarantine)) throw new DirectoryNotFoundException(quarantine);
        using var picker = new OpenFileDialog { InitialDirectory = quarantine, Filter = "로그|*.log", Multiselect = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, "선택 로그를 원래 위치로 복원합니다. 기존 파일은 덮어쓰지 않습니다.", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        int restored = 0;
        var failures = new List<string>();
        foreach (string selected in picker.FileNames)
        {
            try { LogStorageService.Restore(directory, selected); restored++; }
            catch (Exception ex) { failures.Add(Path.GetFileName(selected) + ": " + ex.Message); }
        }
        status.Text = $"복원 {restored}개 / 실패 {failures.Count}개";
        if (failures.Count > 0) MessageBox.Show(this, string.Join(Environment.NewLine, failures.Take(20)), Text);
    }
    private async void DeleteQuarantine()
    {
        if (busy) return;
        try
        {
            string directory = SelectedFolder(Draft().Settings);
            string quarantine = Path.Combine(directory, "_LG09_Quarantine");
            LogStorageService.CheckNoLinks(quarantine);
            if (!Directory.Exists(quarantine)) throw new DirectoryNotFoundException(quarantine);
            using var picker = new OpenFileDialog { InitialDirectory = quarantine, Filter = "격리 로그|*.log", Multiselect = true, CheckFileExists = true, Title = "영구 삭제할 격리 로그 선택" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            if (picker.FileNames.Length > 20) throw new InvalidOperationException("한 번에 최대 20개까지만 삭제할 수 있습니다.");
            var selected = picker.FileNames.Select(p => QuarantinedLogDeletion.Preview(directory, p)).ToArray();
            using var review = new Form { Text = "영구 삭제 확인", Size = new Size(850, 500), StartPosition = FormStartPosition.CenterParent };
            var preview = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both,
                Text = string.Join(Environment.NewLine, selected.Select(p => $"{p.Bytes:N0} bytes | {p.Path}")) };
            var confirm = new Button { Text = "영구 삭제", DialogResult = DialogResult.OK, AutoSize = true, Enabled = false };
            var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
            var agree = new CheckBox { Text = "복구할 수 없는 삭제임을 확인했습니다.", AutoSize = true };
            agree.CheckedChanged += (_, _) => confirm.Enabled = agree.Checked;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42 };
            buttons.Controls.AddRange(new Control[] { agree, confirm, cancel });
            review.Controls.Add(preview); review.Controls.Add(buttons); review.CancelButton = cancel;
            StudioTheme.Apply(review);
            if (review.ShowDialog(this) != DialogResult.OK) return;
            busy = true;
            var result = await Task.Run(() =>
            {
                int count = 0; var failures = new List<string>();
                foreach (var item in selected)
                    try { QuarantinedLogDeletion.Delete(directory, item); count++; }
                    catch (Exception ex) { failures.Add(Path.GetFileName(item.Path) + ": " + ex.Message); }
                return (count, failures);
            });
            if (!IsDisposed) { status.Text = $"영구 삭제 {result.count}개 / 실패 {result.failures.Count}개"; tail.Text = string.Join(Environment.NewLine, result.failures); }
        }
        catch (Exception ex) { if (!IsDisposed) status.Text = ex.Message; }
        finally { busy = false; }
    }
    private void SearchHistory()
    {
        using var dialog = new HistoricalLogDialog(scannedRoot ?? SelectedFolder(Draft().Settings));
        dialog.ShowDialog(this);
    }
    private void Save()
    {
        var draft = Draft();
        if (file == null || original == null || !File.ReadAllBytes(file).AsSpan().SequenceEqual(original)) throw new IOException("설정이 외부에서 변경되었습니다. 다시 읽으세요.");
        if (MessageBox.Show(this, "선택한 파일의 Logging 설정을 저장하시겠습니까? 기존 설정은 백업됩니다." +
            (draft.Settings.AutoCleanup ? "\n주의: AutoCleanup=true는 실행 후 Library의 실제 자동 삭제를 활성화합니다. LG09 수동 격리와 다릅니다." : ""), Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string backup = file + "." + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + ".bak";
        try
        {
            File.WriteAllText(temporary, draft.Edited.ToJsonString(ClientSettingsStore.Pretty) + Environment.NewLine, new UTF8Encoding(true));
            if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(original)) throw new IOException("저장 직전 외부 변경 감지");
            File.Replace(temporary, file, backup);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        Reload(); status.Text = "저장 완료 · 백업: " + backup + " · 재시작 필요";
    }
    private async Task RefreshFiles()
    {
        try
        {
            var settings = Draft().Settings;
            string dir = SelectedFolder(settings);
            if (frameFolder.Checked)
            {
                if (app != "GameViewer") throw new InvalidOperationException("GameViewer 설정을 선택하세요.");
                var section = ClientSettingsStore.Parse(json.Text);
                settings.RetentionDays = settings.ErrorRetentionDays = section[Key(section, "FrameRetentionDays")]?.GetValue<int>() ?? 7;
                settings.MaxTotalSizeMB = section[Key(section, "FrameMaxTotalSizeMB")]?.GetValue<int>() ?? 1024;
            }
            busy = true; json.Enabled = target.Enabled = version.Enabled = fallback.Enabled = frameFolder.Enabled = false; status.Text = "로그 검색 중...";
            var scan = await Task.Run(() => LogStorageService.Scan(dir, settings.RetentionDays, settings.ErrorRetentionDays));
            files.Items.Clear();
            foreach (var entry in scan.Files)
            {
                var row = new ListViewItem(new[] { Path.GetFileName(entry.Path), entry.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), (entry.Bytes / 1024.0).ToString("N1"), entry.Candidate ? "가능" : "-", entry.Path }) { Tag = entry };
                files.Items.Add(row);
            }
            scannedRoot = dir; scannedSettings = settings;
            status.Text = $"{dir} | 조회 {scan.Files.Length:N0}개 / {scan.Bytes / 1048576.0:N1} MB, 정리 후보 {scan.Files.Count(x => x.Candidate)}개, 접근 실패 {scan.Skipped}개" +
                (scan.Limited ? " (탐색 제한: 일부 결과)" : "") + (settings.MaxTotalSizeMB > 0 && scan.Bytes > settings.MaxTotalSizeMB * 1048576L ? " · 용량 기준 초과" : "");
        }
        catch (Exception ex) { status.Text = ex.Message; }
        finally { busy = false; json.Enabled = target.Enabled = version.Enabled = fallback.Enabled = frameFolder.Enabled = true; }
    }
    private void ReadSelected()
    {
        if (files.SelectedItems.Count != 1) throw new InvalidOperationException("로그 파일 하나를 선택하세요.");
        var entry = (LogStorageService.Entry)files.SelectedItems[0].Tag!;
        using var stream = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = Math.Max(0, stream.Length - 256 * 1024);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        char[] buffer = new char[256 * 1024]; int count = reader.ReadBlock(buffer, 0, buffer.Length);
        tail.Text = new string(buffer, 0, count);
    }
    private async void ArchiveSelected()
    {
        if (busy || scannedRoot == null) return;
        string directory = scannedRoot;
        var selected = files.SelectedItems.Cast<ListViewItem>().Select(i => ((LogStorageService.Entry)i.Tag!).Path).ToArray();
        if (selected.Length == 0) { status.Text = "보관할 로그를 선택하세요."; return; }
        using var picker = new SaveFileDialog { Filter = "ZIP 보관 파일|*.zip", FileName = "logs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, "선택 로그를 복사 보관합니다. 원본은 삭제하지 않습니다. 민감 정보가 포함될 수 있습니다.", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        string destination = picker.FileName;
        busy = true;
        try { await Task.Run(() => LogExportService.Archive(directory, destination, selected)); if (!IsDisposed) status.Text = "ZIP 보관 및 SHA-256 검증 완료: " + destination; }
        catch (Exception ex) { if (!IsDisposed) status.Text = ex.Message; }
        finally { busy = false; }
    }
    private void Quarantine()
    {
        if (scannedRoot == null || scannedSettings == null) throw new InvalidOperationException("목록을 먼저 갱신하세요.");
        var selected = files.SelectedItems.Cast<ListViewItem>().Select(i => (LogStorageService.Entry)i.Tag!).Where(x => x.Candidate).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("정리 후보 파일을 선택하세요.");
        if (MessageBox.Show(this, $"{selected.Length}개 과거 로그를 _LG09_Quarantine 폴더로 이동합니다. 영구 삭제하지 않습니다. 실행 중인 프로세스 로그는 건너뜁니다. 계속하시겠습니까?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        int success = 0; var errors = new List<string>();
        foreach (var entry in selected)
            try { LogStorageService.Quarantine(scannedRoot, entry, scannedSettings.RetentionDays, scannedSettings.ErrorRetentionDays); success++; }
            catch (Exception ex) { errors.Add(Path.GetFileName(entry.Path) + ": " + ex.Message); }
        lastQuarantineRoot = scannedRoot; files.Items.Clear(); scannedRoot = null;
        status.Text = $"격리 {success}개, 건너뜀 {errors.Count}개. 목록을 다시 갱신하세요.";
        tail.Text = string.Join(Environment.NewLine, errors);
    }
}
