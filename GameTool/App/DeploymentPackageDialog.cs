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
    private readonly TextBox projectRoot = new() { Dock = DockStyle.Fill };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill };
    private readonly ComboBox target = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private readonly Button publish = new() { Text = "Release 패키지 생성", AutoSize = true };
    private readonly Button verify = new() { Text = "기존 패키지 SHA-256 검사", AutoSize = true };
    private readonly Button patchTools = new() { Text = "릴리스·패키지 검사", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both };
    private CancellationTokenSource? current;
    private static readonly (string Name, string Project)[] Targets =
    {
        ("GameViewer", "GameViewer/App/GameViewer.App.csproj"),
        ("GameTool", "GameTool/GameTool.csproj"),
        ("AccountServer", "GameServer/AccountServer/Game.AccountServer.csproj"),
        ("GatewayServer", "GameServer/GatewayServer/Game.GatewayServer.csproj"),
        ("ZoneServer", "GameServer/ZoneServer/Game.ZoneServer.csproj")
    };

    internal DeploymentPackageDialog(string gameDataRoot)
    {
        Text = "배포 패키지 생성 및 무결성 검증";
        Width = 980; Height = 680;
        target.Items.AddRange(Targets.Select(t => t.Name).Cast<object>().ToArray()); target.SelectedIndex = 0;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(System.Windows.Forms.SizeType.Absolute, 130));
        layout.ColumnStyles.Add(new ColumnStyle(System.Windows.Forms.SizeType.Percent, 100));
        for (int i = 0; i < 4; i++) layout.RowStyles.Add(new RowStyle(System.Windows.Forms.SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(System.Windows.Forms.SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "프로젝트 루트", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, 0);
        layout.Controls.Add(projectRoot, 1, 0);
        layout.Controls.Add(new Label { Text = "출력 폴더", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, 1);
        layout.Controls.Add(destination, 1, 1);
        layout.Controls.Add(new Label { Text = "대상", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, 2);
        layout.Controls.Add(target, 1, 2);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { publish, verify, patchTools, cancel });
        layout.Controls.Add(buttons, 1, 3); layout.Controls.Add(log, 0, 4); layout.SetColumnSpan(log, 2);
        Controls.Add(layout);
        for (DirectoryInfo? d = new DirectoryInfo(Path.GetFullPath(gameDataRoot)); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "GameTool", "GameTool.csproj"))) { projectRoot.Text = d.FullName; break; }
        destination.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MMORPG-Publish-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        publish.Click += async (_, _) => await ExecuteAsync(false);
        verify.Click += async (_, _) => await ExecuteAsync(true);
        cancel.Click += (_, _) => current?.Cancel();
        patchTools.Click += (_, _) => { using var dialog = new PatchReleaseManagerDialog(projectRoot.Text); dialog.ShowDialog(this); };
        FormClosing += (_, e) => { if (current != null) { e.Cancel = true; current.Cancel(); } };
        StudioTheme.Apply(this);
    }

    private void Print(string value) { if (!IsDisposed) log.AppendText(value + Environment.NewLine); }
    private async Task ExecuteAsync(bool verifyOnly)
    {
        if (current != null) return;
        var root = Path.GetFullPath(projectRoot.Text);
        var output = Path.GetFullPath(destination.Text);
        if (IsSubpath(output, root)) { MessageBox.Show(this, "출력 폴더는 프로젝트 바깥을 선택하세요."); return; }
        if (!verifyOnly && (Directory.Exists(output) || File.Exists(output))) { MessageBox.Show(this, "기존 출력 폴더는 덮어쓰지 않습니다."); return; }
        if (!verifyOnly && !File.Exists(Path.Combine(root, Targets[target.SelectedIndex].Project))) { MessageBox.Show(this, "프로젝트 파일이 없습니다."); return; }
        current = new CancellationTokenSource();
        var token = current.Token;
        publish.Enabled = verify.Enabled = false; cancel.Enabled = true; log.Clear();
        try
        {
            if (verifyOnly)
            {
                var result = await Task.Run(() => Verify(output, token), token);
                Print(result);
            }
            else
            {
                var project = Path.Combine(root, Targets[target.SelectedIndex].Project);
                var parent = Path.GetDirectoryName(output)!;
                if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
                string staging = Path.Combine(parent, ".gt08-" + Guid.NewGuid().ToString("N"));
                try
                {
                    Print("dotnet publish 시작: " + project);
                    var result = await ToolExecutionService.RunAsync("dotnet", new[] { "publish", project, "-c", "Release", "-o", staging, "--nologo" }, root, token);
                    Print(result.StandardOutput); if (!string.IsNullOrWhiteSpace(result.StandardError)) Print(result.StandardError);
                    if (result.ExitCode != 0) throw new InvalidOperationException("dotnet publish 실패: " + result.ExitCode);
                    var manifest = await Task.Run(() => CreateManifest(staging, Targets[target.SelectedIndex].Name, token), token);
                    Print("파일 " + manifest + "개 검사 완료");
                    Print(await Task.Run(() => Verify(staging, token), token));
                    token.ThrowIfCancellationRequested();
                    Directory.Move(staging, output);
                    Print("배포 패키지 생성: " + output);
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            }
        }
        catch (OperationCanceledException) { Print("사용자가 취소했습니다."); }
        catch (Exception ex) { Print("오류: " + ex.Message); }
        finally { current.Dispose(); current = null; publish.Enabled = verify.Enabled = true; cancel.Enabled = false; }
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
