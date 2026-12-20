using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only resource inventory. A candidate is never proof that a file is unused.</summary>
internal sealed class ResourceCleanupDialog : Form
{
    private readonly TextBox rootBox = new() { Dock = DockStyle.Fill };
    private readonly Button scanButton = new() { Text = "검사 시작", Width = 110 };
    private readonly Button cancelButton = new() { Text = "취소", Width = 85, Enabled = false };
    private readonly Button exportButton = new() { Text = "CSV 내보내기", Width = 120, Enabled = false };
    private readonly Label summary = new() { Dock = DockStyle.Fill, Text = "검사 전 · 파일은 삭제하지 않습니다." };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AutoGenerateColumns = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, RowHeadersVisible = false };
    private CancellationTokenSource? cts;
    private List<ResourceRow> results = new();

    public ResourceCleanupDialog(string gameDataRoot)
    {
        Text = "리소스 안전 정리 · 읽기 전용";
        Width = 1150; Height = 720; MinimumSize = new Size(850, 500);
        StartPosition = FormStartPosition.CenterParent;
        rootBox.Text = FindProjectRoot(gameDataRoot);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4 };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        top.Controls.Add(rootBox, 0, 0); top.Controls.Add(scanButton, 1, 0);
        top.Controls.Add(cancelButton, 2, 0); top.Controls.Add(exportButton, 3, 0);
        layout.Controls.Add(top, 0, 0); layout.Controls.Add(summary, 0, 1); layout.Controls.Add(grid, 0, 2);
        Controls.Add(layout);
        AddColumn("상태", nameof(ResourceRow.Status), 155);
        AddColumn("경로", nameof(ResourceRow.RelativePath), 530);
        AddColumn("크기 (bytes)", nameof(ResourceRow.Size), 120);
        AddColumn("SHA-256", nameof(ResourceRow.Hash), 265);
        AddColumn("설명", nameof(ResourceRow.Reason), 350);
        scanButton.Click += async (_, _) => await ScanAsync();
        cancelButton.Click += (_, _) => cts?.Cancel();
        exportButton.Click += (_, _) => ExportCsv();
        FormClosing += (_, _) => cts?.Cancel();
    }

    private void AddColumn(string title, string property, int width) =>
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, DataPropertyName = property, Width = width });

    private static string FindProjectRoot(string gameDataRoot)
    {
        var start = new DirectoryInfo(Path.GetFullPath(gameDataRoot));
        for (var d = start; d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "GameViewer")) && Directory.Exists(Path.Combine(d.FullName, "GameTool")))
                return d.FullName;
        return gameDataRoot;
    }

    private async Task ScanAsync()
    {
        string projectRoot;
        try
        {
            projectRoot = Path.GetFullPath(rootBox.Text.Trim());
            if (!Directory.Exists(projectRoot)) throw new DirectoryNotFoundException(projectRoot);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); return; }
        cts?.Dispose(); cts = new CancellationTokenSource();
        var token = cts.Token;
        scanButton.Enabled = false; cancelButton.Enabled = true; exportButton.Enabled = false;
        summary.Text = "검사 중... 파일 변경 없음";
        try
        {
            var rows = await Task.Run(() => Scan(projectRoot, token), token);
            if (IsDisposed) return;
            results = rows;
            grid.DataSource = null; grid.DataSource = results;
            int duplicates = results.Count(x => x.Status == "동일 해시 중복");
            int candidates = results.Count(x => x.Status == "참조 미확인");
            summary.Text = $"검사 {results.Count:N0}개 · 동일 해시 중복 {duplicates:N0}개 · 참조 미확인 {candidates:N0}개 | 삭제 기능 없음";
            exportButton.Enabled = true;
        }
        catch (OperationCanceledException) { summary.Text = "검사가 취소되었습니다. 기존 결과는 유지됩니다."; }
        catch (Exception ex) { summary.Text = "검사 실패"; MessageBox.Show(this, ex.Message, "GT04", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { if (!IsDisposed) { scanButton.Enabled = true; cancelButton.Enabled = false; } }
    }

    private static List<ResourceRow> Scan(string root, CancellationToken token)
    {
        var assetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".dds" };
        var referenceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".json", ".xml", ".xaml", ".txt", ".md", ".props", ".targets", ".csproj" };
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "Bin", "node_modules", ".vs", "__pycache__" };
        var files = new List<string>();
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                var info = new DirectoryInfo(sub);
                if (!excluded.Contains(info.Name) && (info.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
            }
            files.AddRange(Directory.EnumerateFiles(dir));
        }
        var assets = files.Where(p => assetExtensions.Contains(Path.GetExtension(p))).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        // Build an exact-token reference index. Dynamic runtime paths cannot be proven from this index.
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(p => referenceExtensions.Contains(Path.GetExtension(p))))
        {
            token.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            if (info.Length > 8 * 1024 * 1024) continue;
            string content;
            try { content = File.ReadAllText(file); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            // Collect literal filename references only, without assuming runtime-generated paths.
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(content,
                @"[\w.\-/\\ ]+\.(?:png|jpg|jpeg|webp|bmp|dds)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                string value = m.Value.Trim().Replace('\\', '/');
                tokens.Add(value);
                tokens.Add(Path.GetFileName(value));
            }
        }
        var rows = new List<ResourceRow>(assets.Count);
        var hashOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in assets)
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            string hash;
            using (var stream = File.OpenRead(path)) hash = Convert.ToHexString(SHA256.HashData(stream));
            bool hasReference = tokens.Contains(relative) || tokens.Contains(Path.GetFileName(path)) ||
                tokens.Any(t => t.EndsWith("/" + relative, StringComparison.OrdinalIgnoreCase));
            bool duplicate = hashOwner.TryGetValue(hash, out string? original);
            if (!duplicate) hashOwner[hash] = relative;
            rows.Add(new ResourceRow
            {
                RelativePath = relative, Size = new FileInfo(path).Length, Hash = hash,
                Status = duplicate ? "동일 해시 중복" : hasReference ? "문자열 참조 발견" : "참조 미확인",
                Reason = duplicate ? "동일 바이트: " + original + " (삭제 가능 판정 아님)" :
                    hasReference ? "소스/설정에 파일명 문자열 발견" : "정적 문자열 참조 없음 · 동적 참조/아틀라스 확인 필요"
            });
        }
        return rows;
    }

    private void ExportCsv()
    {
        using var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "GT04_resource_audit.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        static string Escape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder("Status,RelativePath,Size,SHA256,Reason\r\n");
        foreach (var row in results)
            sb.Append(Escape(row.Status)).Append(',').Append(Escape(row.RelativePath)).Append(',')
                .Append(row.Size).Append(',').Append(Escape(row.Hash)).Append(',')
                .Append(Escape(row.Reason)).Append("\r\n");
        File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
        summary.Text = "CSV 저장 완료: " + dialog.FileName;
    }

    private sealed class ResourceRow
    {
        public string Status { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public long Size { get; set; }
        public string Hash { get; set; } = "";
        public string Reason { get; set; } = "";
    }
}
