using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT09: read-only dependency audit. Never moves, executes, or deletes scripts.</summary>
internal sealed class ToolDependencyAuditDialog : Form
{
    private readonly TextBox projectRoot = new() { Dock = DockStyle.Fill };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, RowHeadersVisible = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 26 };
    private readonly Button scan = new() { Text = "의존성 검사", AutoSize = true };
    private readonly Button export = new() { Text = "CSV 저장", AutoSize = true, Enabled = false };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private CancellationTokenSource? cts;
    private List<Result> results = new();

    private sealed record Result(string Script, string ReferencedBy, string Classification, string Note);

    internal ToolDependencyAuditDialog(string gameDataPath)
    {
        Text = "Tools PowerShell 의존성 검사 (읽기 전용)";
        Width = 1080; Height = 660; StartPosition = FormStartPosition.CenterParent;
        projectRoot.Text = FindProjectRoot(gameDataPath) ?? "";
        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 78, ColumnCount = 1, RowCount = 2 };
        var pathRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
        pathRow.Controls.Add(new Label { Text = "프로젝트 루트", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        pathRow.Controls.Add(projectRoot, 1, 0);
        var browse = new Button { Text = "찾아보기", Dock = DockStyle.Fill };
        browse.Click += (_, _) => { using var dlg = new FolderBrowserDialog(); if (dlg.ShowDialog(this) == DialogResult.OK) projectRoot.Text = dlg.SelectedPath; };
        pathRow.Controls.Add(browse, 2, 0);
        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill };
        controls.Controls.AddRange(new Control[] { scan, cancel, export,
            new Label { Text = "※ 파일 이동·삭제·실행 없음. 명시적 파일명 참조만 검사합니다.", AutoSize = true, Padding = new Padding(12, 8, 0, 0) } });
        top.Controls.Add(pathRow, 0, 0); top.Controls.Add(controls, 0, 1);
        Controls.Add(grid); Controls.Add(top); Controls.Add(status);
        grid.Columns.Add("Script", "PowerShell 스크립트");
        grid.Columns.Add("References", "참조 파일");
        grid.Columns.Add("Category", "분류");
        grid.Columns.Add("Note", "판단 및 주의");
        scan.Click += async (_, _) => await ScanAsync();
        cancel.Click += (_, _) => cts?.Cancel();
        export.Click += (_, _) => ExportCsv();
        status.Text = "프로젝트 루트에 Tools 및 GameTool 폴더가 있어야 합니다.";
    }

    private static string? FindProjectRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var dir = new DirectoryInfo(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Tools")) && Directory.Exists(Path.Combine(dir.FullName, "GameTool"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private async Task ScanAsync()
    {
        var root = projectRoot.Text.Trim();
        if (!Directory.Exists(Path.Combine(root, "Tools")) || !Directory.Exists(Path.Combine(root, "GameTool")))
        {
            MessageBox.Show(this, "Tools와 GameTool 폴더를 포함하는 프로젝트 루트를 지정하세요."); return;
        }
        cts?.Dispose(); cts = new CancellationTokenSource();
        scan.Enabled = false; cancel.Enabled = true; export.Enabled = false;
        status.Text = "PowerShell 참조 검사 중...";
        try
        {
            var token = cts.Token;
            var rows = await Task.Run(() => Audit(root, token), token);
            if (IsDisposed) return;
            results = rows;
            grid.Rows.Clear();
            foreach (var r in results) grid.Rows.Add(r.Script, r.ReferencedBy, r.Classification, r.Note);
            export.Enabled = results.Count > 0;
            status.Text = $"검사 완료: {results.Count}개 스크립트. 참조 없음은 미사용 증거가 아닙니다.";
        }
        catch (OperationCanceledException) { status.Text = "검사가 취소되었습니다."; }
        catch (Exception ex) { status.Text = "검사 실패"; MessageBox.Show(this, ex.Message, "GT09", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { if (!IsDisposed) { scan.Enabled = true; cancel.Enabled = false; } }
    }

    private static List<Result> Audit(string root, CancellationToken token)
    {
        var tools = Path.Combine(root, "Tools");
        var scripts = Directory.EnumerateFiles(tools, "*.ps1", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        // Only inspect source/config files, not images, generated binaries, or logs.
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".ps1", ".psm1", ".bat", ".cmd", ".py", ".json", ".xml", ".props", ".targets", ".yml", ".yaml", ".md", ".txt", ".csproj" };
        var sources = new List<(string Path, string Content)>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.Split('/').Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase) || part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals("__pycache__", StringComparison.OrdinalIgnoreCase))) continue;
            if (!extensions.Contains(Path.GetExtension(file))) continue;
            try { if (new FileInfo(file).Length <= 2_000_000) sources.Add((rel, File.ReadAllText(file))); }
            catch (IOException) { /* Locked files do not block the audit. */ }
            catch (UnauthorizedAccessException) { /* Unreadable files are skipped. */ }
        }
        var output = new List<Result>();
        foreach (var script in scripts)
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, script).Replace('\\', '/');
            var filename = Path.GetFileName(script);
            var refs = sources.Where(s => !s.Path.Equals(relative, StringComparison.OrdinalIgnoreCase)
                && s.Content.Contains(filename, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList();
            var gameToolRefs = refs.Where(s => s.StartsWith("GameTool/", StringComparison.OrdinalIgnoreCase)).ToList();
            var category = gameToolRefs.Count > 0 ? "GameTool 참조 발견" : refs.Count > 0 ? "외부 참조 발견" : "명시적 참조 미발견";
            var note = gameToolRefs.Count > 0 ? "이관 전 경로·$PSScriptRoot·다른 참조를 모두 검토" :
                refs.Count > 0 ? "다른 도구에서 사용: 자동 이동·삭제 금지" : "동적 호출 가능성 있음: 자동 삭제 금지";
            output.Add(new Result(relative, refs.Count == 0 ? "(없음)" : string.Join("; ", refs), category, note));
        }
        return output;
    }

    private void ExportCsv()
    {
        using var dlg = new SaveFileDialog { Filter = "CSV 파일 (*.csv)|*.csv", FileName = "GameTool_GT09_ScriptDependencies.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        static string Q(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Script,ReferencedBy,Classification,Note" };
        lines.AddRange(results.Select(r => string.Join(",", new[] { r.Script, r.ReferencedBy, r.Classification, r.Note }.Select(Q))));
        File.WriteAllLines(dlg.FileName, lines, new UTF8Encoding(true));
        status.Text = "CSV 저장 완료: " + dlg.FileName;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        cts?.Cancel(); cts?.Dispose();
        base.OnFormClosed(e);
    }
}
