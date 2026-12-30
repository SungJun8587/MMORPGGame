using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT08: explicit, isolated dotnet publish with a SHA256 inventory; never edits live GameData.</summary>
internal sealed class DeploymentPackageDialog : Form
{
    private readonly TextBox projectRoot = new() { Dock = DockStyle.Fill, ReadOnly = true };
    private readonly TextBox baseDirectory = new() { Dock = DockStyle.Fill };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill };
    private readonly ComboBox target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private readonly Button publish = new() { Text = "Release 패키지 생성", AutoSize = true };
    private readonly Button verify = new() { Text = "기존 패키지 SHA-256 검사", AutoSize = true };
    private readonly Button patchTools = new() { Text = "릴리스·패키지 검사", AutoSize = true };
    private readonly Button versions = new() { Text = "버전 이력 / 복구", AutoSize = true };
    private readonly Button reload = new() { Text = "설정 다시 읽기", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both };
    private CancellationTokenSource? current;
    internal bool IsWorkRunning => current != null;
    internal void RequestCancel() => current?.Cancel();
    private bool loadingTargets;

    internal DeploymentPackageDialog(string gameDataRoot)
    {
        Text = "Release 패키지 생성검증";
        Width = 980; Height = 680;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(System.Windows.Forms.SizeType.Absolute, 145));
        layout.ColumnStyles.Add(new ColumnStyle(System.Windows.Forms.SizeType.Percent, 100));
        for (int i = 0; i < 5; i++) layout.RowStyles.Add(new RowStyle(System.Windows.Forms.SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(System.Windows.Forms.SizeType.Percent, 100));
        void Row(string title, Control field, int row)
        {
            layout.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, row);
            layout.Controls.Add(field, 1, row);
        }
        Row("프로젝트 루트", projectRoot, 0);
        Row("출력 기준 폴더", OutputFolderButton.WithPath(baseDirectory), 1);
        Row("대상", target, 2);
        Row("출력 폴더", OutputFolderButton.WithPath(destination), 3);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false };
        buttons.Controls.AddRange(new Control[] { publish, verify, versions, patchTools, reload, cancel });
        layout.Controls.Add(buttons, 1, 4); layout.Controls.Add(log, 0, 5); layout.SetColumnSpan(log, 2);
        Controls.Add(layout);
        // The root is discovered from the workspace, not a machine-specific absolute JSON path.
        foreach (string origin in new[] { gameDataRoot, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(origin)) continue;
            for (DirectoryInfo? d = new DirectoryInfo(Path.GetFullPath(origin)); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "GameTool", "GameTool.csproj")))
                { projectRoot.Text = d.FullName; break; }
            if (!string.IsNullOrWhiteSpace(projectRoot.Text)) break;
        }
        baseDirectory.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "MMORPG-Publish-" + DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        target.SelectedIndexChanged += (_, _) => { if (!loadingTargets) UpdateDestination(); };
        baseDirectory.TextChanged += (_, _) => { if (!loadingTargets) UpdateDestination(); };
        reload.Click += (_, _) => ReloadSettings();
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F5 && current == null) { ReloadSettings(); e.Handled = true; } };
        publish.Click += async (_, _) => await ExecuteAsync(false);
        verify.Click += async (_, _) => await ExecuteAsync(true);
        cancel.Click += (_, _) => current?.Cancel();
        versions.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(projectRoot.Text)) { MessageBox.Show(this, "프로젝트 루트를 찾을 수 없습니다."); return; }
            using var dialog = new ReleaseVersionsDialog(projectRoot.Text); dialog.ShowDialog(this);
        };
        patchTools.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(projectRoot.Text)) { MessageBox.Show(this, "프로젝트 루트를 찾을 수 없습니다."); return; }
            using var dialog = new PatchReleaseManagerDialog(projectRoot.Text); dialog.ShowDialog(this);
        };
        FormClosing += (_, e) => { if (current != null) { e.Cancel = true; current.Cancel(); } };
        ReloadSettings();
        StudioTheme.Apply(this);
    }

    private void Print(string value) { if (!IsDisposed) log.AppendText(value + Environment.NewLine); }

    private void ReloadSettings()
    {
        if (current != null) return;
        string? previousId = (target.SelectedItem as ProjectBuildTarget)?.Id;
        loadingTargets = true;
        target.Items.Clear();
        publish.Enabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(projectRoot.Text)) throw new DirectoryNotFoundException("프로젝트 루트를 찾을 수 없습니다.");
            var loader = ProjectHealthSettingsLoader.Load(projectRoot.Text);
            Print("Release 대상 설정: " + loader.SettingsPath);
            foreach (var entry in loader.Settings.BuildTargets.Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.PublishProject)))
            {
                try
                {
                    string project = loader.ResolvePublishProject(entry);
                    target.Items.Add(entry);
                    if (!File.Exists(project)) Print("[확인 필요] 프로젝트 파일 없음: " + project);
                }
                catch (Exception ex) { Print("[확인 필요] " + entry.Id + ": " + ex.Message); }
            }
            for (int i = 0; i < target.Items.Count; i++)
                if (target.Items[i] is ProjectBuildTarget entry && string.Equals(entry.Id, previousId, StringComparison.OrdinalIgnoreCase))
                { target.SelectedIndex = i; break; }
            if (target.SelectedIndex < 0 && target.Items.Count > 0) target.SelectedIndex = 0;
            publish.Enabled = target.SelectedItem is ProjectBuildTarget;
            if (!publish.Enabled) Print("PublishProject가 지정된 활성화 대상이 없습니다.");
            UpdateDestination();
        }
        catch (Exception ex) { Print("Release 설정 읽기 실패: " + ex.Message); }
        finally { loadingTargets = false; }
    }

    private void UpdateDestination()
    {
        if (target.SelectedItem is not ProjectBuildTarget selected || string.IsNullOrWhiteSpace(baseDirectory.Text)) return;
        try
        {
            ProjectHealthSettingsLoader.ValidatePublishTargetId(selected.Id);
            destination.Text = Path.Combine(baseDirectory.Text.Trim(), selected.Id);
        }
        catch (Exception ex) { destination.Clear(); Print("출력 경로 오류: " + ex.Message); }
    }

    private async Task ExecuteAsync(bool verifyOnly)
    {
        if (current != null) return;
        string root, output;
        string? project = null, targetId = null, createParent = null;
        try
        {
            if (string.IsNullOrWhiteSpace(projectRoot.Text) || string.IsNullOrWhiteSpace(destination.Text))
                throw new InvalidDataException("프로젝트 루트 및 출력 폴더를 확인하세요.");
            root = Path.GetFullPath(projectRoot.Text.Trim());
            output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination.Text.Trim()));
            if (IsSubpath(output, root) || string.Equals(output, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("출력 폴더는 프로젝트 바깥을 선택하세요.");
            if (!verifyOnly)
            {
                if (target.SelectedItem is not ProjectBuildTarget selected) throw new InvalidDataException("Release 대상을 선택하세요.");
                var loader = ProjectHealthSettingsLoader.Load(root);
                var fresh = loader.GetTarget(selected.Id);
                // Read the same JSON again before starting, so disabled/changed targets are not used.
                project = loader.ResolvePublishProject(fresh);
                targetId = fresh.Id;
                if (!File.Exists(project)) throw new FileNotFoundException("프로젝트 파일이 없습니다.", project);
                if (Directory.Exists(output) || File.Exists(output))
                    throw new IOException("기존 출력 폴더는 덮어쓰지 않습니다. 기존 패키지를 검증하거나 다른 출력 폴더를 지정하세요.");
                string parent = Path.GetDirectoryName(output) ?? throw new IOException("유효한 출력 상위 폴더가 필요합니다.");
                if (!Directory.Exists(parent))
                {
                    if (string.IsNullOrWhiteSpace(baseDirectory.Text)) throw new DirectoryNotFoundException(parent);
                    string configuredBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory.Text.Trim()));
                    // Automatically create only the selected date/batch folder, not arbitrary missing ancestors.
                    if (!string.Equals(parent, configuredBase, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(output, Path.Combine(configuredBase, targetId), StringComparison.OrdinalIgnoreCase) ||
                        File.Exists(parent) || !Directory.Exists(Path.GetDirectoryName(parent)))
                        throw new DirectoryNotFoundException("출력 기준 폴더의 상위 폴더가 존재해야 합니다: " + parent);
                    createParent = parent;
                }
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Release 경로 확인", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        if (!verifyOnly)
        {
            var preflight = OperationPreflight.Publish(root, output, new[] { project! }, newParent: createParent);
            if (!OperationPreflightDialog.Confirm(this, "Release 패키지", $"{targetId} / Release\n{output}", preflight)) return;
        }
        current = new CancellationTokenSource();
        var token = current.Token;
        publish.Enabled = verify.Enabled = versions.Enabled = patchTools.Enabled = reload.Enabled = false;
        target.Enabled = baseDirectory.Enabled = destination.Enabled = false;
        cancel.Enabled = true; log.Clear();
        try
        {
            if (verifyOnly)
            {
                var result = await Task.Run(() => Verify(output, token), token);
                Print(result);
            }
            else
            {
                if (createParent != null) Directory.CreateDirectory(createParent);
                string parent = Path.GetDirectoryName(output)!;
                if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
                string staging = Path.Combine(parent, ".gt08-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Print("Release 대상: " + targetId);
                    Print("출력 폴더: " + output);
                    Print("dotnet publish 시작: " + project);
                    var result = await ToolExecutionService.RunAsync("dotnet", new[] { "publish", project!, "-c", "Release", "-o", staging, "--nologo" }, root, token);
                    Print(result.StandardOutput); if (!string.IsNullOrWhiteSpace(result.StandardError)) Print(result.StandardError);
                    if (result.ExitCode != 0) throw new InvalidOperationException("dotnet publish 실패: " + result.ExitCode);
                    var manifest = await Task.Run(() => CreateManifest(staging, targetId!, token), token);
                    Print("파일 " + manifest + "개 검사 완료");
                    Print(await Task.Run(() => Verify(staging, token), token));
                    token.ThrowIfCancellationRequested();
                    Directory.Move(staging, output);
                    Print("배포 패키지 생성: " + output);
                    Print("버전 SHA-256 기준 기록 중…");
                    Print(await ReleaseVersionStore.RecordSuccessAsync(root, output, targetId!, "Release 패키지", token));
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            }
        }
        catch (OperationCanceledException) { Print("사용자가 취소했습니다."); }
        catch (Exception ex) { Print("오류: " + ex.Message); }
        finally
        {
            current.Dispose(); current = null;
            publish.Enabled = target.SelectedItem is ProjectBuildTarget;
            verify.Enabled = versions.Enabled = patchTools.Enabled = reload.Enabled = true;
            target.Enabled = baseDirectory.Enabled = destination.Enabled = true;
            cancel.Enabled = false;
        }
    }

    private static bool IsSubpath(string path, string root) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar).StartsWith(
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private sealed record Entry(string Path, long Size, string Sha256);
    private sealed record Manifest(string Target, string GeneratedUtc, Entry[] Files);
    private const string ManifestName = "gt08.manifest.json";
    private static string[] Files(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .Where(p => !string.Equals(Path.GetFileName(p), ManifestName, StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p, StringComparer.Ordinal).ToArray();
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static int CreateManifest(string folder, string name, CancellationToken token)
    {
        var entries = new List<Entry>();
        foreach (string file in Files(folder))
        {
            token.ThrowIfCancellationRequested();
            entries.Add(new Entry(Path.GetRelativePath(folder, file).Replace('\\', '/'), new FileInfo(file).Length, Hash(file)));
        }
        File.WriteAllText(Path.Combine(folder, ManifestName), JsonSerializer.Serialize(
            new Manifest(name, DateTime.UtcNow.ToString("O"), entries.ToArray()), new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return entries.Count;
    }
    private static string Verify(string folder, CancellationToken token)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        string manifestPath = Path.Combine(folder, ManifestName);
        if (!File.Exists(manifestPath)) throw new FileNotFoundException("GT08 매니페스트가 없습니다.", manifestPath);
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath)) ?? throw new InvalidDataException("잘못된 매니페스트");
        var actual = Files(folder).Select(p => Path.GetRelativePath(folder, p).Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (Path.IsPathRooted(entry.Path) || entry.Path.Split('/').Contains("..") || !listed.Add(entry.Path)) throw new InvalidDataException("잘못된 파일 경로: " + entry.Path);
            string path = Path.GetFullPath(Path.Combine(folder, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsSubpath(path, folder) || !File.Exists(path)) throw new InvalidDataException("파일 누락: " + entry.Path);
            if (new FileInfo(path).Length != entry.Size || !string.Equals(Hash(path), entry.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 불일치: " + entry.Path);
        }
        if (!actual.SetEquals(listed)) throw new InvalidDataException("매니페스트 외 추가 파일 또는 누락된 항목이 있습니다.");
        return "SHA-256 검증 통과: " + listed.Count + "개 파일 (배포 적합성 및 실행 검증은 별도 필요)";
    }
}
