using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only workspace checks. No builds, scripts, or destructive repairs run automatically.</summary>
internal sealed class ProjectHealthDialog : Form
{
    private readonly string repositoryRoot;
    private readonly string? gameDataRoot;
    private readonly ListView results = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
    private readonly Label summary = new() { Dock = DockStyle.Top, Height = 42, TextAlign = ContentAlignment.MiddleLeft };

    internal ProjectHealthDialog(string repositoryRoot, string? gameDataRoot)
    {
        this.repositoryRoot = repositoryRoot;
        this.gameDataRoot = gameDataRoot;
        Text = "프로젝트 상태 점검";
        Width = 900; Height = 560; MinimumSize = new Size(650, 400);
        StartPosition = FormStartPosition.CenterParent;
        results.Columns.Add("상태", 90);
        results.Columns.Add("검사 항목", 220);
        results.Columns.Add("상세", 550);
        var refresh = new Button { Text = "다시 검사 (F5)", Dock = DockStyle.Top, Height = 38 };
        refresh.Click += (_, _) => Inspect();
        Controls.Add(results);
        Controls.Add(summary);
        Controls.Add(refresh);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F5) { Inspect(); e.Handled = true; } };
        Inspect();
    }

    private void Inspect()
    {
        results.BeginUpdate();
        results.Items.Clear();
        int ok = 0, warning = 0;
        void Add(bool valid, string name, string description)
        {
            if (valid) ok++; else warning++;
            var row = new ListViewItem(valid ? "정상" : "확인 필요") { ForeColor = valid ? Color.DarkGreen : Color.DarkOrange };
            row.SubItems.Add(name);
            row.SubItems.Add(description);
            results.Items.Add(row);
        }
        try
        {
            Add(File.Exists(Path.Combine(repositoryRoot, "GameTool", "GameTool.csproj")), "GameTool 프로젝트", repositoryRoot);
            foreach (string name in new[] { "GameViewer", "GameServer", "Library" })
                Add(Directory.Exists(Path.Combine(repositoryRoot, name)), name + " 폴더", Path.Combine(repositoryRoot, name));
            string scripts = Path.Combine(repositoryRoot, "GameTool", "Scripts");
            Add(Directory.Exists(scripts), "통합 스크립트", scripts);
            if (Directory.Exists(scripts))
            {
                foreach (string name in new[] { "Client", "Server", "Tool" })
                    Add(Directory.Exists(Path.Combine(scripts, name)), name + " 스크립트", Path.Combine(scripts, name));
                int count = Directory.EnumerateFiles(scripts, "*", SearchOption.AllDirectories)
                    .Count(f => f.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase));
                Add(count > 0, "실행 스크립트", $"Python/PowerShell {count}개 발견");
            }
            bool dataValid = !string.IsNullOrWhiteSpace(gameDataRoot) && Directory.Exists(Path.Combine(gameDataRoot, "Maps"));
            Add(dataValid, "GameData / Maps", dataValid ? gameDataRoot! : "GameData를 선택하고 새로 고침하세요.");
            if (dataValid)
            {
                int mapCount = Directory.EnumerateFiles(Path.Combine(gameDataRoot!, "Maps"), "*.map.json").Count();
                Add(mapCount > 0, "월드 맵", $"맵 파일 {mapCount}개");
            }
        }
        catch (Exception ex)
        {
            Add(false, "점검 중 오류", ex.Message);
        }
        finally
        {
            summary.Text = $"  정상 {ok}개  |  확인 필요 {warning}개  |  읽기 전용 검사 (파일 변경 없음)";
            results.EndUpdate();
        }
    }
}
