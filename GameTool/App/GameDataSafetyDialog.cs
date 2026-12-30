using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only JSON integrity scan and explicitly requested, non-destructive snapshot.</summary>
internal sealed class GameDataSafetyDialog : Form
{
    private readonly string root;
    private readonly ListView results = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    private readonly Label summary = new() { Dock = DockStyle.Bottom, Height = 32 };
    private readonly Button combined = new() { Text = "통합 무결성 검사", Width = 145 };
    private readonly Button export = new() { Text = "결과 저장", Width = 95 };
    private readonly Button scan = new() { Text = "JSON 정합성 검사", Width = 155 };
    private readonly Button references = new() { Text = "JSON 참조 검사", Width = 145 };
    private readonly Button worldAudit = new() { Text = "월드 데이터 관계 검사", Width = 175 };
    private readonly Button backup = new() { Text = "GameData 백업", Width = 155 };
    private readonly Button restore = new() { Text = "백업 비교 / 선택 복원", Width = 180 };
    private readonly Button cancel = new() { Text = "중단", Width = 80, Enabled = false };
    private CancellationTokenSource? active;

    internal GameDataSafetyDialog(string gameDataRoot)
    {
        root = Path.GetFullPath(gameDataRoot);
        Text = "GameData 정합성 / 안전 백업";
        Width = 1120; Height = 640; MinimumSize = new Size(680, 420);
        StartPosition = FormStartPosition.CenterParent;
        results.Columns.Add("상태", 110);
        results.Columns.Add("파일", 490);
        results.Columns.Add("내용", 320);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 90, Padding = new Padding(8), AutoScroll = true, WrapContents = true };
        toolbar.Controls.AddRange(new Control[] { combined, scan, references, worldAudit, backup, restore, export, cancel });
        Controls.Add(results); Controls.Add(summary); Controls.Add(toolbar);
        summary.Text = "  검사 작업은 읽기 전용입니다. 백업은 선택한 위치에 새 ZIP 파일만 생성합니다.";
        combined.Click += async (_, _) => await RunCombinedAsync();
        export.Click += (_, _) => ExportResults();
        scan.Click += async (_, _) => await RunAsync(false);
        references.Click += async (_, _) => await ScanReferencesAsync();
        worldAudit.Click += (_, _) => OpenWorldAudit();
        backup.Click += async (_, _) => await RunAsync(true);
        restore.Click += async (_, _) => await RestoreAsync();
        cancel.Click += (_, _) => active?.Cancel();
        FormClosing += (_, e) => { if (active != null) { active.Cancel(); e.Cancel = true; } };
    }


    // Reuse the existing schema-aware audit instead of implementing a competing
    // ID registry. It validates Monster/Npc/Spawn/Block, quests, maps and assets.
    private void OpenWorldAudit()
    {
        if (active != null) return;
        if (!Directory.Exists(Path.Combine(root, "Maps")))
        {
            MessageBox.Show(this, "GameData/Maps 폴더가 없어 월드 데이터 검사를 시작할 수 없습니다.",
                "월드 데이터 검사", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            using var dialog = new WorldAuditDialog(root);
            dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "월드 데이터 검사 오류",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RestoreAsync()
    {
        if (active != null) return;
        if (!Directory.Exists(root)) { MessageBox.Show(this, "GameData 폴더가 없습니다."); return; }
        using var picker = new OpenFileDialog { Filter = "ZIP 백업 (*.zip)|*.zip", Title = "비교할 GameData 백업 선택" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        string archivePath = picker.FileName;
        List<RestoreEntry> entries;
        try { entries = await Task.Run(() => InspectArchive(archivePath)); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "백업 검사 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
        using var selection = new Form { Text = "백업 변경 파일 비교 / 선택 복원", Width = 850, Height = 580, StartPosition = FormStartPosition.CenterParent };
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true };
        list.Columns.Add("상태", 110); list.Columns.Add("상대 경로", 620);
        foreach (var entry in entries)
        {
            var row = new ListViewItem(entry.Status) { Tag = entry, Checked = false };
            row.SubItems.Add(entry.RelativePath); list.Items.Add(row);
        }
        var info = new Label { Dock = DockStyle.Top, Height = 50, Text = $"  백업 항목 {entries.Count}개. 변경되거나 누락된 파일만 선택해 복원합니다.\n  복원 전 기존 GameData 전체를 별도 ZIP으로 안전 백업합니다." };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var apply = new Button { Text = "선택 파일 복원", Width = 145 };
        var close = new Button { Text = "닫기", Width = 90, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(apply); buttons.Controls.Add(close);
        selection.Controls.Add(list); selection.Controls.Add(info); selection.Controls.Add(buttons);
        apply.Click += async (_, _) =>
        {
            var chosen = list.CheckedItems.Cast<ListViewItem>().Select(x => (RestoreEntry)x.Tag!).Where(x => x.Status != "동일").ToList();
            if (chosen.Count == 0) { MessageBox.Show(selection, "변경된 복원 대상 파일을 선택하세요."); return; }
            using var save = new SaveFileDialog { Filter = "ZIP 백업 (*.zip)|*.zip", Title = "복원 전 안전 백업 저장 위치", FileName = "GameData-before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip" };
            if (save.ShowDialog(selection) != DialogResult.OK) return;
            string safetyPath = Path.GetFullPath(save.FileName);
            if (File.Exists(safetyPath) || IsInsideRoot(safetyPath)) { MessageBox.Show(selection, "안전 백업은 GameData 외부의 새로운 ZIP 경로를 선택하세요."); return; }
            if (MessageBox.Show(selection, $"선택한 {chosen.Count}개 파일을 복원합니다.\n먼저 전체 GameData 백업을 생성합니다. 계속할까요?", "복원 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            apply.Enabled = false; close.Enabled = false;
            try
            {
                await Task.Run(() =>
                {
                    // Back up first; if this fails, do not touch game data.
                    Process(safetyPath, new Progress<(string, string, string)>(_ => { }), CancellationToken.None);
                    RestoreFilesTransactional(archivePath, chosen);
                });
                MessageBox.Show(selection, $"복원 완료: {chosen.Count}개 파일\n복원 전 백업: {safetyPath}");
                selection.DialogResult = DialogResult.OK; selection.Close();
            }
            catch (Exception ex) { MessageBox.Show(selection, "복원 중 오류: " + ex.Message + "\n복원 전 백업: " + safetyPath, "오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { apply.Enabled = true; close.Enabled = true; }
        };
        selection.ShowDialog(this);
    }

    private sealed record RestoreEntry(string RelativePath, string Status, string? ExistingSha256, string ArchiveSha256);

    private static string ComputeSha256(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    private bool IsInsideRoot(string path) => path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || string.Equals(path, root, StringComparison.OrdinalIgnoreCase);

    private string SafeTarget(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.StartsWith('/') || name.Contains(':')) throw new InvalidDataException("허용되지 않는 ZIP 경로: " + name);
        var parts = name.Split('/');
        if (parts.Any(x => x is "" or "." or "..")) throw new InvalidDataException("허용되지 않는 ZIP 경로: " + name);
        var target = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!IsInsideRoot(target)) throw new InvalidDataException("GameData 외부 경로: " + name);
        var parent = Path.GetDirectoryName(target)!;
        while (IsInsideRoot(parent))
        {
            if ((File.Exists(parent) || Directory.Exists(parent)) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("링크 경로 복원 금지: " + name);
            parent = Path.GetDirectoryName(parent)!;
        }
        if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("링크 파일 복원 금지: " + name);
        return target;
    }

    private List<RestoreEntry> InspectArchive(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<RestoreEntry>();
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            var target = SafeTarget(entry.FullName);
            if (!seen.Add(target)) throw new InvalidDataException("ZIP 내 중복 경로: " + entry.FullName);
            string archiveHash;
            using (var archiveStream = entry.Open()) archiveHash = ComputeSha256(archiveStream);
            string? existingHash = null;
            if (File.Exists(target))
            {
                using var existingStream = File.OpenRead(target);
                existingHash = ComputeSha256(existingStream);
            }
            string status = existingHash == null ? "누락" :
                string.Equals(existingHash, archiveHash, StringComparison.Ordinal) ? "동일" : "변경";
            result.Add(new RestoreEntry(entry.FullName, status, existingHash, archiveHash));
        }
        return result;
    }

    // Stream.Read is allowed to return fewer bytes than requested even before EOF.
    // Fill each comparison block so ZIP decompression and file streams are compared
    // by content rather than by their individual read chunk boundaries.
    private static bool StreamsEqual(Stream a, Stream b)
    {
        var aa = new byte[65536];
        var bb = new byte[65536];
        while (true)
        {
            int countA = ReadBlock(a, aa);
            int countB = ReadBlock(b, bb);
            if (countA != countB) return false;
            if (countA == 0) return true;
            if (!aa.AsSpan(0, countA).SequenceEqual(bb.AsSpan(0, countB))) return false;
        }
    }

    private static int ReadBlock(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    // Stage every selected file before changing any target. Roll back only files touched by
    // this operation; preserve the complete safety ZIP as a second recovery option.
    private void RestoreFilesTransactional(string archivePath, List<RestoreEntry> chosen)
    {
        var staged = new List<(string target, string temp, string? original)>();
        var applied = new List<(string target, string? original)>();
        bool preserveRecoveryFiles = false;
        try
        {
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var item in chosen)
                {
                    var entry = archive.GetEntry(item.RelativePath) ?? throw new InvalidDataException("ZIP 항목 누락: " + item.RelativePath);
                    string target = SafeTarget(item.RelativePath);
                    // The selection dialog may stay open while files or the ZIP change.
                    // Abort before modifying anything if the inspected bytes are stale.
                    string? currentHash = null;
                    if (File.Exists(target))
                    {
                        using var currentStream = File.OpenRead(target);
                        currentHash = ComputeSha256(currentStream);
                    }
                    if (!string.Equals(currentHash, item.ExistingSha256, StringComparison.Ordinal))
                        throw new IOException("검사 후 대상 파일이 변경되었습니다. 백업 비교를 다시 실행하세요: " + item.RelativePath);
                    using (var sourceCheck = entry.Open())
                        if (!string.Equals(ComputeSha256(sourceCheck), item.ArchiveSha256, StringComparison.Ordinal))
                            throw new IOException("검사 후 백업 ZIP 내용이 변경되었습니다. 백업 비교를 다시 실행하세요: " + item.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    string temp = target + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var source = entry.Open()) using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(output);
                    string? original = File.Exists(target) ? target + ".original-" + Guid.NewGuid().ToString("N") + ".tmp" : null;
                    staged.Add((target, temp, original));
                }
            }
            foreach (var item in staged)
            {
                // Re-check links after staging to reduce the window for path substitution.
                SafeTarget(Path.GetRelativePath(root, item.target).Replace('\\', '/'));
                // Detect external edits between staging and the actual replacement.
                var selected = chosen.First(x => string.Equals(SafeTarget(x.RelativePath), item.target, StringComparison.OrdinalIgnoreCase));
                string? beforeApplyHash = null;
                if (File.Exists(item.target))
                {
                    using var current = File.OpenRead(item.target);
                    beforeApplyHash = ComputeSha256(current);
                }
                if (!string.Equals(beforeApplyHash, selected.ExistingSha256, StringComparison.Ordinal))
                    throw new IOException("복원 중 대상 파일이 변경되었습니다: " + item.target);
                if (item.original == null && File.Exists(item.target))
                    throw new IOException("복원 준비 중 새 파일이 생성되었습니다: " + item.target);
                if (item.original != null)
                {
                    if (!File.Exists(item.target))
                        throw new IOException("복원 준비 중 원본 파일이 사라졌습니다: " + item.target);
                    File.Copy(item.target, item.original, false);
                }
                File.Move(item.temp, item.target, true);
                applied.Add((item.target, item.original));
            }
            using var verify = ZipFile.OpenRead(archivePath);
            foreach (var item in chosen)
            {
                using var expected = (verify.GetEntry(item.RelativePath) ?? throw new InvalidDataException("ZIP 항목 누락")).Open();
                using var actual = File.OpenRead(SafeTarget(item.RelativePath));
                if (!StreamsEqual(expected, actual)) throw new IOException("복원 후 검증 실패: " + item.RelativePath);
            }
        }
        catch (Exception ex)
        {
            var rollbackErrors = new List<string>();
            for (int i = applied.Count - 1; i >= 0; --i)
            {
                var item = applied[i];
                try
                {
                    if (item.original == null) File.Delete(item.target);
                    else File.Copy(item.original, item.target, true);
                }
                catch (Exception rollback) { rollbackErrors.Add(item.target + ": " + rollback.Message); }
            }
            if (rollbackErrors.Count > 0)
            {
                // Never discard per-file recovery copies when rollback is incomplete.
                preserveRecoveryFiles = true;
                throw new IOException("복원 실패 및 일부 롤백 실패. 원본 임시 사본을 보존했습니다. 복원 전 전체 백업도 확인하세요. " + string.Join("; ", rollbackErrors), ex);
            }
            throw new IOException("복원 실패: 변경 파일을 원래 상태로 롤백했습니다. " + ex.Message, ex);
        }
        finally
        {
            foreach (var item in staged)
            {
                try { if (File.Exists(item.temp)) File.Delete(item.temp); } catch { }
                if (!preserveRecoveryFiles)
                    try { if (item.original != null && File.Exists(item.original)) File.Delete(item.original); } catch { }
            }
        }
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> callback;
        internal InlineProgress(Action<T> callback) => this.callback = callback;
        public void Report(T value) => callback(value);
    }

    private async Task RunCombinedAsync()
    {
        if (active != null) return;
        if (!Directory.Exists(root)) { MessageBox.Show(this, "GameData 폴더가 없습니다."); return; }
        using var source = new CancellationTokenSource();
        active = source;
        combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = false;
        cancel.Enabled = true;
        results.Items.Clear();
        summary.Text = "JSON 구문 / 명시적 파일 참조 / 월드 관계 / Excel 열기 검사 중…";
        try
        {
            var issues = await Task.Run(() =>
            {
                var report = new List<(string State, string File, string Message)>();
                var collector = new InlineProgress<(string, string, string)>(x => report.Add(x));
                try
                {
                    int errors = ScanReferences(collector, source.Token, out int inspected);
                    report.Add((inspected == 0 ? "경고" : "정보", "JSON", $"{inspected}개 검사 / 구문·파일 참조 오류 {errors}개"));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { report.Add(("오류", "JSON 검사", "검사 미완료: " + ex.Message)); }
                source.Token.ThrowIfCancellationRequested();
                if (Directory.Exists(Path.Combine(root, "Maps")))
                {
                    try
                    {
                        foreach (var issue in WorldAuditDialog.Audit(root, source.Token))
                            report.Add((issue.Level == "ERROR" ? "오류" : issue.Level == "WARN" ? "경고" : "정보", issue.File, issue.Message));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { report.Add(("오류", "월드 검사", "검사 미완료: " + ex.Message)); }
                }
                else report.Add(("경고", "Maps", "GameData/Maps 없음: 월드 관계 검사 미수행"));
                source.Token.ThrowIfCancellationRequested();
                int workbookCount = 0;
                foreach (var file in Directory.EnumerateFiles(root, "*.xlsx", SearchOption.TopDirectoryOnly))
                {
                    source.Token.ThrowIfCancellationRequested();
                    if (Path.GetFileName(file).StartsWith("~$", StringComparison.Ordinal) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    workbookCount++;
                    try
                    {
                        using var book = new ClosedXML.Excel.XLWorkbook(file);
                        if (book.Worksheets.Count == 0) report.Add(("경고", Path.GetFileName(file), "워크시트 없음"));
                    }
                    catch (Exception ex) { report.Add(("오류", Path.GetFileName(file), "Excel 열기 실패: " + ex.Message)); }
                }
                report.Add((workbookCount == 0 ? "경고" : "정보", "Excel", $"루트 XLSX {workbookCount}개 열기 검사. 셀 동기화·추가 ID 관계는 미검증."));
                return report;
            }, source.Token);
            results.BeginUpdate();
            try
            {
                foreach (var item in issues)
                {
                    var row = new ListViewItem(item.State) { ForeColor = item.State == "오류" ? Color.DarkRed : item.State == "경고" ? Color.DarkGoldenrod : SystemColors.WindowText };
                    row.SubItems.Add(item.File); row.SubItems.Add(item.Message); results.Items.Add(row);
                }
            }
            finally { results.EndUpdate(); }
            summary.Text = $"통합 검사 완료 | 오류 {issues.Count(i => i.State == "오류")} | 경고 {issues.Count(i => i.State == "경고")} | 읽기 전용";
            try { DevelopmentWorkspaceService.AddHistory(root, "DataIntegrity", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {summary.Text}"); }
            catch (Exception ex) { summary.Text += " | 이력 저장 실패: " + ex.Message; }
        }
        catch (OperationCanceledException) { summary.Text = "통합 검사 중단 (완료 결과 없음)"; }
        catch (Exception ex) { summary.Text = "통합 검사 실패: " + ex.Message; }
        finally
        {
            active = null;
            combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = true;
            cancel.Enabled = false;
        }
    }

    private void ExportResults()
    {
        if (active != null || results.Items.Count == 0) return;
        using var picker = new SaveFileDialog { Filter = "JSON 결과|*.json", FileName = "GameData-Integrity.json" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var data = results.Items.Cast<ListViewItem>().Select(row => new { State = row.Text, File = row.SubItems[1].Text, Message = row.SubItems[2].Text }).ToArray();
            File.WriteAllText(picker.FileName, JsonSerializer.Serialize(new { Root = root, CreatedUtc = DateTime.UtcNow, Summary = summary.Text, Issues = data }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "결과 저장 실패"); }
    }

    private async Task ScanReferencesAsync()
    {
        if (active != null) return;
        if (!Directory.Exists(root)) { MessageBox.Show(this, "GameData 폴더가 없습니다."); return; }
        using var cts = new CancellationTokenSource();
        active = cts;
        combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = false;
        cancel.Enabled = true;
        results.Items.Clear();
        var progress = new Progress<(string state, string file, string message)>(x =>
        {
            var row = new ListViewItem(x.state);
            row.SubItems.Add(x.file); row.SubItems.Add(x.message);
            row.ForeColor = x.state == "오류" ? Color.DarkRed : SystemColors.WindowText;
            results.Items.Add(row);
        });
        try
        {
            var count = await Task.Run(() => ScanReferences(progress, cts.Token), cts.Token);
            summary.Text = $"  참조 검사 완료: 문제 {count}개 (파일 경로 참조만 검사)";
        }
        catch (OperationCanceledException) { summary.Text = "  참조 검사 취소"; }
        catch (Exception ex) { summary.Text = "  참조 검사 실패: " + ex.Message; }
        finally { active = null; combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = true; cancel.Enabled = false; }
    }

    private int ScanReferences(IProgress<(string, string, string)> progress, CancellationToken token) => ScanReferences(progress, token, out _);

    private int ScanReferences(IProgress<(string, string, string)> progress, CancellationToken token, out int inspected)
    {
        inspected = 0;
        // Conservative scan: only explicit relative file-path keys. IDs require
        // schema-specific registries and are intentionally not guessed here.
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "filePath", "assetPath", "texturePath", "modelPath", "imagePath" };
        int errors = 0;
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var relative = Path.GetRelativePath(root, file);
                inspected++;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var stack = new Stack<JsonElement>(); stack.Push(doc.RootElement);
                    while (stack.Count > 0)
                    {
                        var element = stack.Pop();
                        if (element.ValueKind == JsonValueKind.Array)
                            foreach (var child in element.EnumerateArray()) stack.Push(child);
                        else if (element.ValueKind == JsonValueKind.Object)
                            foreach (var prop in element.EnumerateObject())
                            {
                                stack.Push(prop.Value);
                                if (!keys.Contains(prop.Name) || prop.Value.ValueKind != JsonValueKind.String) continue;
                                var value = prop.Value.GetString();
                                if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value) || value.Contains(':')) continue;
                                var candidate = Path.GetFullPath(Path.Combine(root, value.Replace('/', Path.DirectorySeparatorChar)));
                                if (!IsInsideRoot(candidate) || !File.Exists(candidate))
                                { errors++; progress.Report(("오류", relative, $"{prop.Name}: {value} (파일 없음/범위 밖)")); }
                            }
                    }
                }
                catch (JsonException ex) { errors++; progress.Report(("오류", relative, "JSON 구문: " + ex.Message)); }
            }
        }
        return errors;
    }

    private async Task RunAsync(bool createBackup)
    {
        if (active != null) return;
        if (!Directory.Exists(root)) { MessageBox.Show(this, "GameData 폴더가 없습니다."); return; }
        string? destination = null;
        if (createBackup)
        {
            using var picker = new SaveFileDialog { Filter = "ZIP 백업 (*.zip)|*.zip", FileName = "GameData-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip", Title = "백업 파일 저장 위치" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            destination = Path.GetFullPath(picker.FileName);
            if (File.Exists(destination)) { MessageBox.Show(this, "기존 백업을 덮어쓰지 않습니다. 다른 이름을 선택하세요."); return; }
            if (destination.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { MessageBox.Show(this, "백업 ZIP은 GameData 폴더 바깥에 저장하세요."); return; }
        }
        using var cts = new CancellationTokenSource();
        active = cts; combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = false; cancel.Enabled = true;
        results.Items.Clear();
        var progress = new Progress<(string state, string file, string message)>(x =>
        {
            var row = new ListViewItem(x.state); row.SubItems.Add(x.file); row.SubItems.Add(x.message);
            row.ForeColor = x.state == "오류" ? Color.DarkRed : SystemColors.WindowText;
            results.Items.Add(row); summary.Text = "  처리 중: " + results.Items.Count + "개";
        });
        try
        {
            var report = await Task.Run(() => Process(destination, progress, cts.Token), cts.Token);
            summary.Text = $"  완료: JSON {report.jsonCount}개 검사 / 오류 {report.errors}개" + (destination == null ? "" : " / 백업 완료");
        }
        catch (OperationCanceledException) { summary.Text = "  작업이 취소되었습니다. 임시 백업은 제거됩니다."; }
        catch (Exception ex) { summary.Text = "  실패: " + ex.Message; MessageBox.Show(this, ex.Message, "GameData 검사", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { active = null; combined.Enabled = export.Enabled = scan.Enabled = references.Enabled = worldAudit.Enabled = backup.Enabled = restore.Enabled = true; cancel.Enabled = false; }
    }

    private (int jsonCount, int errors) Process(string? destination, IProgress<(string, string, string)> progress, CancellationToken token)
    {
        // Avoid following directory links outside GameData and exclude transient build files.
        var files = new List<string>();
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
            foreach (var file in Directory.EnumerateFiles(dir))
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                    !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                    !file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) files.Add(file);
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        int count = 0, errors = 0;
        foreach (var file in files.Where(x => x.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested(); count++;
            string relative = Path.GetRelativePath(root, file);
            try
            {
                using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 256 });
                progress.Report(("정상", relative, "JSON 구문 정상"));
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
            { errors++; progress.Report(("오류", relative, ex.Message)); }
        }
        if (destination != null)
        {
            token.ThrowIfCancellationRequested();
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        archive.CreateEntryFromFile(file, Path.GetRelativePath(root, file).Replace('\\', '/'), CompressionLevel.Optimal);
                    }
                token.ThrowIfCancellationRequested();
                // Move only after a complete archive is written; never replace an existing backup.
                File.Move(temp, destination);
                progress.Report(("백업", Path.GetFileName(destination), $"{files.Count}개 파일 저장"));
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return (count, errors);
    }
}
