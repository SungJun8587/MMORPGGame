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

/// <summary>Read-only preflight for GT01-GT13. Does not execute scripts or delete files.</summary>
internal sealed class IntegrationHealthDialog : Form
{
    private readonly TextBox rootPath = new() { Width = 620 };
    private readonly Button scan = new() { Text = "환경 진단", AutoSize = true };
    private readonly Button export = new() { Text = "CSV 저장", AutoSize = true, Enabled = false };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly Label summary = new() { Dock = DockStyle.Bottom, Height = 32 };
    private CancellationTokenSource? token;
    private List<CheckResult> results = new();
    private sealed record CheckResult(string Severity, string Area, string Item, string Detail);
    private static readonly (string Area, string Relative)[] Required =
    {
        ("GT10", "GameTool/Scripts/Client/Diagnostics/Measure-GameViewerBuildTime.ps1"),
        ("GT11", "GameTool/Scripts/Client/Build/Verify-GameSolutionBuild.ps1"),
        ("GT12", "GameTool/Scripts/Client/Build/Build-GameViewer.ps1"),
        ("GT13", "GameTool/Scripts/Client/Deployment/Publish-GameViewer.ps1"),
        ("GT13", "GameTool/Scripts/Server/Deployment/Publish-GameServer.ps1"),
        ("스크립트 감사", "GameTool/Scripts/Tool/Diagnostics/Audit-GameToolScripts.py"),
        ("캐시 검사", "GameTool/Scripts/Client/Build/Clear-ClientBuildCache.py"),
        ("맵 검사", "GameTool/Scripts/Client/Map/Remove-LegacyMapAssets.ps1"),
        ("아틀라스 검사", "GameTool/Scripts/Client/Assets/Atlas/RemoveLegacyAtlas.ps1"),
        ("Project", "GameTool/GameTool.csproj"),
        ("Project", "GameViewer/App/GameViewer.App.csproj")
    };
    public IntegrationHealthDialog()
    {
        Text = "통합 환경 진단 (읽기 전용)";
        Width = 1080; Height = 660; StartPosition = FormStartPosition.CenterParent;
        grid.Columns.Add("Severity", "상태"); grid.Columns.Add("Area", "구분");
        grid.Columns.Add("Item", "항목"); grid.Columns.Add("Detail", "상세");
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 76, Padding = new Padding(8), AutoScroll = true };
        top.Controls.Add(new Label { Text = "프로젝트 루트", AutoSize = true, Margin = new Padding(3, 8, 5, 0) });
        top.Controls.Add(rootPath);
        var browse = new Button { Text = "찾기", AutoSize = true };
        browse.Click += (_, _) => { using var dlg = new FolderBrowserDialog(); if (dlg.ShowDialog(this) == DialogResult.OK) rootPath.Text = dlg.SelectedPath; };
        top.Controls.Add(browse); top.Controls.Add(scan); top.Controls.Add(cancel); top.Controls.Add(export);
        Controls.Add(grid); Controls.Add(summary); Controls.Add(top);
        rootPath.Text = FindRoot() ?? "";
        scan.Click += async (_, _) => await RunAsync();
        cancel.Click += (_, _) => token?.Cancel();
        export.Click += (_, _) => SaveCsv();
        FormClosing += (_, _) => token?.Cancel();
    }
    private static string? FindRoot()
    {
        foreach (var origin in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (DirectoryInfo? d = new DirectoryInfo(origin); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "GameTool", "GameTool.csproj"))) return d.FullName;
        return null;
    }
    private async Task RunAsync()
    {
        if (token != null) return;
        var folder = rootPath.Text.Trim();
        if (!Directory.Exists(folder) || !File.Exists(Path.Combine(folder, "GameTool", "GameTool.csproj")))
        { MessageBox.Show(this, "GameTool/GameTool.csproj가 있는 프로젝트 루트를 선택하세요."); return; }
        token = new CancellationTokenSource(); scan.Enabled = false; cancel.Enabled = true; export.Enabled = false;
        try
        {
            var checkedResults = await Task.Run(() => Inspect(folder, token.Token), token.Token);
            if (IsDisposed) return;
            results = checkedResults;
            grid.Rows.Clear();
            foreach (var r in results) grid.Rows.Add(r.Severity, r.Area, r.Item, r.Detail);
            summary.Text = $"총 {results.Count}건 / 오류 {results.Count(x => x.Severity == "오류")} / 주의 {results.Count(x => x.Severity == "주의")}";
            export.Enabled = true;
        }
        catch (OperationCanceledException) { summary.Text = "진단 취소됨"; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "진단 실패"); }
        finally { token.Dispose(); token = null; scan.Enabled = true; cancel.Enabled = false; }
    }
    private static List<CheckResult> Inspect(string root, CancellationToken ct)
    {
        var items = new List<CheckResult>();
        foreach (var (area, relative) in Required)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            items.Add(new CheckResult(File.Exists(full) ? "정상" : "오류", area, relative, File.Exists(full) ? "파일 존재" : "필수 파일 없음"));
        }
        var project = Path.Combine(root, "GameTool", "GameTool.csproj");
        var xml = File.ReadAllText(project);
        foreach (var (_, relative) in Required.Where(x => x.Relative.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)))
        {
            ct.ThrowIfCancellationRequested();
            var shortPath = relative.Substring("GameTool/".Length).Replace('/', '\\');
            items.Add(new CheckResult(xml.Contains(shortPath, StringComparison.OrdinalIgnoreCase) ? "정상" : "주의", "빌드 복사", shortPath,
                xml.Contains(shortPath, StringComparison.OrdinalIgnoreCase) ? "csproj 출력 복사 설정 확인" : "csproj Content 복사 설정 확인 필요"));

        }
        foreach (var script in Required.Where(x => x.Relative.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)))
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.Combine(root, script.Relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file)) continue;
            var body = File.ReadAllText(file);
            if (body.Contains("$PSScriptRoot", StringComparison.OrdinalIgnoreCase))
                items.Add(new CheckResult("정보", "경로 의존성", script.Relative, "$PSScriptRoot 사용: 실행 위치에 따른 경로 계산 확인 권장"));
        }
        items.Add(new CheckResult("정보", "안전", "검사 범위", "정적 파일·설정 검사만 수행. 빌드/스크립트 실행 및 삭제 없음"));
        return items;
    }
    private void SaveCsv()
    {
        using var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "GameTool_GT14_Health.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Severity,Area,Item,Detail" };
        lines.AddRange(results.Select(x => string.Join(",", new[] { x.Severity, x.Area, x.Item, x.Detail }.Select(Q))));
        File.WriteAllLines(dlg.FileName, lines, new UTF8Encoding(true));
    }
}
