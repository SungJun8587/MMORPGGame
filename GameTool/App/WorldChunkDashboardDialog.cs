using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.Tool;

// Read-only dashboard. Editing is delegated to the existing editors.
internal sealed class WorldChunkDashboardDialog : Form
{
    private readonly string gameData;
    private readonly ComboBox zones = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly DataGridView results = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 32 };
    private readonly Button scan = new() { Text = "청크·LOD 검사", AutoSize = true };
    private readonly Button road = new() { Text = "도로 데이터 검사", AutoSize = true };
    private readonly Button export = new() { Text = "CSV 내보내기", AutoSize = true };
    private readonly List<(string Level, string Source, string Message)> entries = new();
    private bool busy;

    public WorldChunkDashboardDialog(string data)
    {
        gameData = Path.GetFullPath(data);
        Text = "청크·LOD·도로 통합 관리 (읽기 전용)";
        Width = 1100; Height = 720; StartPosition = FormStartPosition.CenterParent;
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 45, Padding = new Padding(8, 5, 0, 0) };
        toolbar.Controls.Add(new Label { Text = "Zone", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        toolbar.Controls.Add(zones); toolbar.Controls.Add(scan); toolbar.Controls.Add(road); toolbar.Controls.Add(export);
        results.Columns.Add("Severity", "수준"); results.Columns.Add("Source", "파일 / 위치"); results.Columns.Add("Message", "검사 결과");
        results.Columns[0].FillWeight = 12; results.Columns[1].FillWeight = 42; results.Columns[2].FillWeight = 46;
        Controls.Add(results); Controls.Add(toolbar); Controls.Add(status);
        for (int i = 1; i <= 32; i++)
            if (File.Exists(Path.Combine(gameData, "Maps", $"zone{i}.map.json"))) zones.Items.Add(i);
        if (zones.Items.Count == 0) zones.Items.Add(1);
        zones.SelectedIndex = 0;
        scan.Click += async (_, _) => await RunAsync(false);
        road.Click += async (_, _) => await RunAsync(true);
        export.Click += (_, _) => ExportCsv();
        status.Text = "검사는 파일을 변경하지 않습니다. 청크 교체 및 도로 편집은 기존 편집기를 사용하세요.";
    }

    private async Task RunAsync(bool checkRoad)
    {
        if (busy || zones.SelectedItem is not int zone) return;
        busy = true; scan.Enabled = road.Enabled = false;
        entries.Clear(); results.Rows.Clear(); status.Text = "검사 진행 중...";
        try
        {
            var found = await Task.Run(() =>
            {
                var list = new List<(string Level, string Source, string Message)>();
                void Add(string source, string message, string level) => list.Add((level, source, message));
                if (checkRoad) CheckRoad(zone, Add);
                else
                {
                    string root = Path.Combine(MapAssetPaths.Resolve(gameData), $"Zone{zone}", "Ground");
                    ChunkIntegrityAudit.Scan(root, Add);
                }
                return list;
            });
            if (IsDisposed) return;
            entries.AddRange(found);
            results.SuspendLayout();
            foreach (var item in entries) results.Rows.Add(item.Level, item.Source, item.Message);
            results.ResumeLayout();
            status.Text = $"Zone{zone} | 전체 {entries.Count:N0}건 · ERROR {entries.Count(x => x.Level == "ERROR"):N0} · WARN {entries.Count(x => x.Level == "WARN"):N0}";
        }
        catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "검사 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { busy = false; if (!IsDisposed) scan.Enabled = road.Enabled = true; }
    }

    private void CheckRoad(int zone, Action<string, string, string> add)
    {
        // The current road designer is Zone1-specific; do not apply its 500x500 rules to other zones.
        if (zone != 1) { add($"Zone{zone}", "도로 설계 데이터 검사는 현재 Zone1 전용입니다.", "INFO"); return; }
        string projectRoot = Directory.GetParent(gameData)?.FullName ?? gameData;
        string path = Path.Combine(projectRoot, "Tools", "Zone1RoadDesign", "RoadPaths.json");
        if (!File.Exists(path)) { add(path, "RoadPaths.json을 찾을 수 없습니다. 도로 데이터 위치를 확인하세요.", "WARN"); return; }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Array)
        { add(path, "paths 배열이 없습니다.", "ERROR"); return; }
        int index = 0;
        foreach (var item in paths.EnumerateArray())
        {
            string id = $"{path} / paths[{index++}]";
            if (!item.TryGetProperty("width", out var w) || !w.TryGetDouble(out double width) || !double.IsFinite(width) || width <= 0 || width > 100)
                add(id, "도로 폭이 0보다 크고 100 이하인지 확인하세요.", "ERROR");
            if (!item.TryGetProperty("points", out var pts) || pts.ValueKind != JsonValueKind.Array || pts.GetArrayLength() < 2)
            { add(id, "도로 좌표는 2개 이상이어야 합니다.", "ERROR"); continue; }
            int pIndex = 0;
            foreach (var p in pts.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() < 2 ||
                    !p[0].TryGetDouble(out double x) || !p[1].TryGetDouble(out double y) ||
                    !double.IsFinite(x) || !double.IsFinite(y) || x < 0 || x >= 500 || y < 0 || y >= 500)
                    add(id, $"좌표 {pIndex}가 Zone1 범위를 벗어나거나 잘못되었습니다.", "ERROR");
                pIndex++;
            }
        }
        add(path, $"도로 {index}개 기본 형식 검사 완료. 연결성·충돌 검사는 기존 도로 편집기의 검사를 사용하세요.", "INFO");
    }

    private void ExportCsv()
    {
        if (entries.Count == 0) { MessageBox.Show(this, "먼저 검사를 실행하세요."); return; }
        using var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "GT05_Audit.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var lines = new List<string> { "Level,Source,Message" };
        lines.AddRange(entries.Select(x => $"{Quote(x.Level)},{Quote(x.Source)},{Quote(x.Message)}"));
        File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
        status.Text = "CSV 저장 완료: " + dialog.FileName;
    }
}
