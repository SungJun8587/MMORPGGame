using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

// GT06: Read-only client/server JSON audit. Never exports private server fields or overwrites files.
internal sealed class ClientDataAuditDialog : Form
{
    private readonly TextBox source = new() { Width = 570 };
    private readonly TextBox client = new() { Width = 570 };
    private readonly Button run = new() { Text = "비교 검사", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly Button verifyData = new() { Text = "데이터 매니페스트 검증", AutoSize = true };
    private readonly Button verifyAssets = new() { Text = "에셋 매니페스트 검증", AutoSize = true };
    private readonly Button deploy = new() { Text = "클라이언트 데이터 배포", AutoSize = true };
    private readonly Button save = new() { Text = "CSV 내보내기", AutoSize = true };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 30 };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect };
    private readonly List<(string Level, string File, string Detail)> findings = new();
    private CancellationTokenSource? cancellation;

    public ClientDataAuditDialog(string gameData)
    {
        Text = "클라이언트 데이터 비교 및 무결성 검사";
        Width = 1100; Height = 720; MinimumSize = new Size(780, 480);
        StartPosition = FormStartPosition.CenterParent;
        source.Text = gameData;
        client.Text = Path.Combine(Path.GetDirectoryName(gameData.TrimEnd(Path.DirectorySeparatorChar)) ?? gameData, "GameViewer", "GameData");
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(10) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        AddPath(top, 0, "서버 GameData", source);
        AddPath(top, 1, "클라이언트 GameData", client);
        var controls = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8) };
        controls.Controls.AddRange(new Control[] { run, verifyData, verifyAssets, deploy, cancel, save });
        grid.Columns.Add("level", "구분"); grid.Columns.Add("file", "파일"); grid.Columns.Add("detail", "내용");
        Controls.Add(grid); Controls.Add(status); Controls.Add(controls); Controls.Add(top);
        run.Click += async (_, _) => await ScanAsync();
        verifyData.Click += async (_, _) => await VerifyExternalAsync(false);
        verifyAssets.Click += async (_, _) => await VerifyExternalAsync(true);
        deploy.Click += (_, _) => { using var dlg = new ClientDataDeploymentDialog(source.Text, client.Text); dlg.ShowDialog(this); };
        cancel.Click += (_, _) => cancellation?.Cancel();
        save.Click += (_, _) => ExportCsv();
        FormClosing += (_, _) => cancellation?.Cancel();
        status.Text = "읽기 전용 검사입니다. 서버 데이터를 클라이언트로 복사하지 않습니다.";
    }
    private static void AddPath(TableLayoutPanel panel, int row, string label, TextBox input)
    {
        panel.RowCount = row + 1;
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        input.Dock = DockStyle.Fill;
        panel.Controls.Add(input, 1, row);
        var browse = new Button { Text = "찾기", Dock = DockStyle.Fill };
        browse.Click += (_, _) => { using var dlg = new FolderBrowserDialog(); if (dlg.ShowDialog() == DialogResult.OK) input.Text = dlg.SelectedPath; };
        panel.Controls.Add(browse, 2, row);
    }
    private async Task ScanAsync()
    {
        if (cancellation != null) return;
        string serverRoot = source.Text.Trim(), clientRoot = client.Text.Trim();
        if (!Directory.Exists(serverRoot) || !Directory.Exists(clientRoot))
        { MessageBox.Show(this, "두 GameData 폴더가 모두 존재해야 합니다."); return; }
        if (Path.GetFullPath(serverRoot).TrimEnd('\\', '/') .Equals(Path.GetFullPath(clientRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        { MessageBox.Show(this, "서버와 클라이언트 경로는 달라야 합니다."); return; }
        cancellation = new CancellationTokenSource(); SetBusy(true);
        grid.Rows.Clear(); findings.Clear(); status.Text = "검사 중...";
        try
        {
            var token = cancellation.Token;
            var rows = await Task.Run(() => Inspect(serverRoot, clientRoot, token), token);
            if (IsDisposed) return;
            findings.AddRange(rows);
            foreach (var item in findings) grid.Rows.Add(item.Level, item.File, item.Detail);
            status.Text = $"검사 완료: {findings.Count}개 항목 (파일 변경 없음)";
        }
        catch (OperationCanceledException) { if (!IsDisposed) status.Text = "검사가 취소되었습니다."; }
        catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "GT06 검사 오류"); }
        finally { cancellation?.Dispose(); cancellation = null; if (!IsDisposed && !Disposing) SetBusy(false); }
    }
    // GT51: Reuse the canonical Tools verifiers. No manifest is generated or modified.
    private void SetBusy(bool busy)
    {
        run.Enabled = !busy;
        verifyData.Enabled = !busy;
        verifyAssets.Enabled = !busy;
        deploy.Enabled = !busy;
        cancel.Enabled = busy;
    }

    private static string FindRepositoryRoot(string folder)
    {
        var current = new DirectoryInfo(Path.GetFullPath(folder));
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "GameTool", "Scripts", "Data", "Manifest", "manage_game_data_manifest.py")) &&
                File.Exists(Path.Combine(current.FullName, "GameTool", "Scripts", "Data", "Manifest", "manage_asset_manifest.py")))
                return current.FullName;
            current = current.Parent;
        }
        throw new FileNotFoundException("GameTool/Scripts/Client/Data/Manifest 매니페스트 검증 스크립트가 있는 저장소 폴더를 찾을 수 없습니다.");
    }

    private async Task VerifyExternalAsync(bool assets)
    {
        if (cancellation != null) return;
        string serverRoot = source.Text.Trim(), clientRoot = client.Text.Trim();
        if (!Directory.Exists(serverRoot) || !Directory.Exists(clientRoot))
        {
            MessageBox.Show(this, "서버와 클라이언트 GameData 폴더를 먼저 확인하세요.");
            return;
        }
        string repo;
        try { repo = FindRepositoryRoot(serverRoot); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        {
            MessageBox.Show(this, ex.Message, "GT51 도구 확인");
            return;
        }
        cancellation = new CancellationTokenSource();
        SetBusy(true);
        grid.Rows.Clear(); findings.Clear();
        status.Text = "GT51 매니페스트 검증 중... (읽기 전용)";
        try
        {
            var token = cancellation.Token;
            string script = Path.Combine(repo, "GameTool", "Scripts", "Data", "Manifest", assets ? "manage_asset_manifest.py" : "manage_game_data_manifest.py");
            var targets = assets
                ? new[] { ("서버 Assets", Path.Combine(repo, "GameServer", "Assets")),
                          ("클라이언트 Assets", Path.Combine(repo, "GameViewer", "Assets")) }
                : new[] { ("서버 GameData", serverRoot), ("클라이언트 GameData", clientRoot) };
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(target.Item2))
                {
                    findings.Add(("주의", target.Item1, "폴더가 없어 검증을 건너뜀: " + target.Item2));
                    continue;
                }
                var lines = new List<string>();
                var args = new List<string>();
                // python <script> verify --root <path> [--scope ...]
                args.Add(script); args.Add("verify"); args.Add("--root"); args.Add(target.Item2);
                if (!assets) { args.Add("--scope"); args.Add(target.Item1.StartsWith("서버", StringComparison.Ordinal) ? "server" : "client"); }
                int exit = await ToolProcessRunner.RunAsync("python", args, repo,
                    line => { lock (lines) lines.Add(line); }, token);
                var detail = string.Join(" | ", lines.Where(x => !string.IsNullOrWhiteSpace(x)).TakeLast(5));
                findings.Add((exit == 0 ? "일치" : "오류", target.Item1,
                    (exit == 0 ? "매니페스트 검증 성공" : "매니페스트 검증 실패") + " (exit=" + exit + ") " + detail));
            }
            if (!IsDisposed && !Disposing)
            {
                foreach (var f in findings) grid.Rows.Add(f.Level, f.File, f.Detail);
                status.Text = "GT51 검증 완료: " + findings.Count + "개 결과 (파일 변경 없음)";
            }
        }
        catch (OperationCanceledException) { if (!IsDisposed && !Disposing) status.Text = "GT51 검증 취소됨"; }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                findings.Add(("오류", "GT51", ex.Message));
                foreach (var f in findings) grid.Rows.Add(f.Level, f.File, f.Detail);
                status.Text = "GT51 검증 실패: Python 설치 및 GameTool/Scripts/Client/Data/Manifest 경로를 확인하세요.";
            }
        }
        finally
        {
            cancellation?.Dispose(); cancellation = null;
            if (!IsDisposed && !Disposing) SetBusy(false);
        }
    }

    private static List<(string Level, string File, string Detail)> Inspect(string server, string client, CancellationToken ct)
    {
        var rows = new List<(string, string, string)>();
        var serverFiles = EnumerateJson(server, ct);
        var clientFiles = EnumerateJson(client, ct);
        foreach (var rel in serverFiles.Keys.Union(clientFiles.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            bool hasServer = serverFiles.TryGetValue(rel, out var a), hasClient = clientFiles.TryGetValue(rel, out var b);
            if (!hasServer) { rows.Add(("정보", rel, "클라이언트 전용 JSON (삭제 대상 아님)")); continue; }
            if (!hasClient) { rows.Add(("주의", rel, "클라이언트에 없음 (공개 대상 여부 정책 확인 필요)")); continue; }
            try
            {
                using var sa = JsonDocument.Parse(File.ReadAllBytes(a!), new JsonDocumentOptions { AllowTrailingCommas = false });
                using var sb = JsonDocument.Parse(File.ReadAllBytes(b!), new JsonDocumentOptions { AllowTrailingCommas = false });
                var ha = Hash(a!, ct); var hb = Hash(b!, ct);
                if (ha == hb) rows.Add(("일치", rel, "SHA-256 동일"));
                else rows.Add(("차이", rel, "내용이 다름 — 서버 전용 필드가 있을 수 있으므로 직접 복사 금지"));
            }
            catch (JsonException ex) { rows.Add(("오류", rel, "JSON 파싱 오류: " + ex.Message)); }
            catch (IOException ex) { rows.Add(("오류", rel, "파일 읽기 오류: " + ex.Message)); }
        }
        VerifyManifest(client, clientFiles, rows, ct);
        return rows;
    }
    private static Dictionary<string, string> EnumerateJson(string root, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!result.TryAdd(rel, path)) throw new InvalidDataException("대소문자 충돌: " + rel);
        }
        return result;
    }
    private static string Hash(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        using var sha = SHA256.Create();
        byte[] buffer = new byte[65536]; int count;
        while ((count = file.Read(buffer, 0, buffer.Length)) != 0) { ct.ThrowIfCancellationRequested(); sha.TransformBlock(buffer, 0, count, null, 0); }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }
    private static void VerifyManifest(string root, Dictionary<string, string> files, List<(string, string, string)> rows, CancellationToken ct)
    {
        if (!files.TryGetValue("Manifest.json", out var path)) { rows.Add(("주의", "Manifest.json", "클라이언트 매니페스트 없음")); return; }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!doc.RootElement.TryGetProperty("files", out var entries) || entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("files 배열이 없습니다.");
            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                string rel = entry.GetProperty("path").GetString() ?? "";
                if (Path.IsPathRooted(rel) || rel.Split('/', '\\').Any(p => p == ".." || p == ".") || !declared.Add(rel))
                { rows.Add(("오류", rel, "매니페스트 경로가 잘못되었거나 중복됨")); continue; }
                if (!files.TryGetValue(rel, out var actual)) { rows.Add(("오류", rel, "매니페스트에만 존재")); continue; }
                long size = entry.GetProperty("size").GetInt64();
                string digest = entry.GetProperty("sha256").GetString() ?? "";
                if (new FileInfo(actual).Length != size || !string.Equals(Hash(actual, ct), digest, StringComparison.OrdinalIgnoreCase))
                    rows.Add(("오류", rel, "매니페스트 크기 또는 SHA-256 불일치"));
            }
            foreach (var rel in files.Keys.Where(x => !x.Equals("Manifest.json", StringComparison.OrdinalIgnoreCase) && !declared.Contains(x)))
                rows.Add(("주의", rel, "매니페스트에서 누락"));
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidDataException || ex is KeyNotFoundException || ex is InvalidOperationException)
        { rows.Add(("오류", "Manifest.json", "매니페스트 구조 오류: " + ex.Message)); }
    }
    private void ExportCsv()
    {
        if (findings.Count == 0) { MessageBox.Show(this, "먼저 검사를 실행하세요."); return; }
        using var dlg = new SaveFileDialog { Filter = "CSV 파일|*.csv", FileName = "GT06_ClientDataAudit.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        File.WriteAllLines(dlg.FileName, new[] { "Level,File,Detail" }.Concat(findings.Select(f => string.Join(",", Q(f.Level), Q(f.File), Q(f.Detail)))), new UTF8Encoding(true));
        status.Text = "CSV 저장 완료: " + dlg.FileName;
    }
}
