using System;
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
        results.ShowGroups = true;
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
        results.Groups.Clear();
        int ok = 0, warning = 0, skipped = 0;
        void Add(ListViewGroup group, string name, string detail, bool? valid)
        {
            if (valid == true) ok++; else if (valid == false) warning++; else skipped++;
            var row = new ListViewItem(valid == true ? "정상" : valid == false ? "확인 필요" : "미검사")
            { Group = group, ForeColor = valid == true ? Color.DarkGreen : valid == false ? Color.DarkOrange : Color.Gray };
            row.SubItems.Add(name);
            row.SubItems.Add(detail);
            results.Items.Add(row);
        }
        try
        {
            var loader = ProjectHealthSettingsLoader.Load(repositoryRoot);
            foreach (var definition in loader.Settings.Groups)
            {
                var group = new ListViewGroup(definition.Name);
                results.Groups.Add(group);
                foreach (var check in definition.Checks)
                {
                    string name = check?.Name ?? "검사 항목";
                    try
                    {
                        if (check == null || string.IsNullOrWhiteSpace(check.Name))
                            throw new InvalidDataException("검사 항목 이름 누락");
                        if (!check.Enabled)
                        { Add(group, name, "설정에서 비활성화", null); continue; }
                        string path = loader.ResolveCheckPath(check, gameDataRoot);
                        switch (check.Type)
                        {
                            case "File": Add(group, name, path, File.Exists(path)); break;
                            case "Directory": Add(group, name, path, Directory.Exists(path)); break;
                            case "FileCount":
                                if (!Directory.Exists(path)) { Add(group, name, path + " (폴더 없음)", false); break; }
                                if (check.MinCount < 1) throw new InvalidDataException("MinCount는 1 이상이어야 합니다.");
                                ProjectHealthSettingsLoader.ValidatePatterns(check.Patterns);
                                var options = new EnumerationOptions { RecurseSubdirectories = check.Recursive, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint, MatchCasing = MatchCasing.CaseInsensitive };
                                int count = check.Patterns.SelectMany(p => Directory.EnumerateFiles(path, p, options)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                                Add(group, name, $"{count}개 발견 (최소 {check.MinCount}개) | {path}", count >= check.MinCount);
                                break;
                            default: throw new InvalidDataException("알 수 없는 Type: " + check.Type);
                        }
                    }
                    catch (Exception ex) { Add(group, name, ex.Message, false); }
                }
            }
        }
        catch (Exception ex)
        {
            var group = new ListViewGroup("설정 오류");
            results.Groups.Add(group);
            Add(group, "ProjectHealthSettings.json", ex.Message, false);
        }
        finally
        {
            summary.Text = $"  정상 {ok}개  |  확인 필요 {warning}개  |  미검사 {skipped}개  |  읽기 전용 검사";
            results.EndUpdate();
        }
    }
}
