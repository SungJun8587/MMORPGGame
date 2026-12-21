using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only snapshot of managed processes, crash holds and recent reports.</summary>
internal sealed partial class ServerManagerDialog
{
    private sealed class OperationsSnapshot
    {
        public string Server { get; set; } = "";
        public string Process { get; set; } = "";
        public string Tcp { get; set; } = "";
        public string Cpu { get; set; } = "";
        public string Memory { get; set; } = "";
        public string Hold { get; set; } = "";
        public int CrashReports { get; set; }
        public int VerifiedStops { get; set; }
        public int FailedStops { get; set; }
        public string LastStop { get; set; } = "기록 없음";
    }

    private static string OperationsCrashDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MMORPGGame", "GameTool", "CrashReports");

    // Never trust report contents to control a process. All dashboard reads are bounded.
    private static IReadOnlyList<JsonElement> ReadRecentReports(string directory, int limit)
    {
        var reports = new List<JsonElement>();
        if (limit <= 0 || !Directory.Exists(directory)) return reports;
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                .Where(p => !string.Equals(Path.GetFileName(p), "restart-holds.json", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => Path.GetFileName(p), StringComparer.Ordinal)
                .Take(limit).ToArray();
        }
        catch (IOException) { return reports; }
        catch (UnauthorizedAccessException) { return reports; }
        foreach (string file in files)
        {
            try
            {
                if (new FileInfo(file).Length > 256 * 1024) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    reports.Add(doc.RootElement.Clone());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return reports;
    }

    private static string ReportServer(JsonElement report)
    {
        if (!report.TryGetProperty("server", out var value) || value.ValueKind != JsonValueKind.String) return "";
        return value.GetString() ?? "";
    }

    private List<OperationsSnapshot> CaptureOperationsSnapshot()
    {
        var result = new List<OperationsSnapshot>();
        var shutdowns = ReadRecentReports(ShutdownHistoryDirectory, 300).ToArray();
        var crashes = ReadRecentReports(OperationsCrashDirectory, 300).ToArray();
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.IsNewRow) continue;
            string server = row.Cells["Name"].Value?.ToString() ?? "";
            if (server.Length == 0) continue;
            var record = new OperationsSnapshot
            {
                Server = server,
                Process = row.Cells["State"].Value?.ToString() ?? "-",
                Tcp = row.Cells["Health"].Value?.ToString() ?? "미점검",
                Cpu = row.Cells["Cpu"].Value?.ToString() ?? "-",
                Memory = row.Cells["Memory"].Value?.ToString() ?? "-",
                Hold = crashHolds.Contains(server) ? "재시작 차단" : "차단 없음",
                CrashReports = crashes.Count(r => string.Equals(ReportServer(r), server, StringComparison.OrdinalIgnoreCase))
            };
            foreach (var history in shutdowns.Where(r => string.Equals(ReportServer(r), server, StringComparison.OrdinalIgnoreCase)))
            {
                string classification = ClassifyShutdownHistory(history, out _);
                if (classification == "정상 종료") record.VerifiedStops++;
                else record.FailedStops++;
                if (record.LastStop == "기록 없음") record.LastStop = classification;
            }
            result.Add(record);
        }
        return result;
    }

    private void ShowOperationsDashboard()
    {
        using var dialog = new Form
        {
            Text = "서버 통합 관제 (읽기 전용)",
            Width = 1120, Height = 590, MinimumSize = new System.Drawing.Size(760, 420),
            StartPosition = FormStartPosition.CenterParent
        };
        var table = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        foreach (var (name, title) in new[]
        {
            ("Server", "서버"), ("Process", "관리 프로세스"), ("Tcp", "TCP 상태"),
            ("Cpu", "CPU (%)"), ("Memory", "메모리 (MB)"), ("Hold", "재시작 차단"),
            ("Crashes", "장애 보고서"), ("Verified", "정상 종료"),
            ("Failed", "종료 이상"), ("Last", "최근 종료")
        }) table.Columns.Add(name, title);
        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 55, Padding = new Padding(10),
            Text = "최근 최대 300개 종료 이력·장애 보고서를 집계합니다. CPU/메모리/TCP는 메인 화면의 마지막 관측값입니다. " +
                   "과거 추이나 DB 저장 무결성을 증명하지 않습니다."
        };
        var reload = new Button { Text = "현재 상태 다시 읽기", AutoSize = true };
        var statistics = new Button { Text = "종료·장애 통계", AutoSize = true };
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        top.Controls.Add(reload);
        top.Controls.Add(statistics);
        statistics.Click += (_, _) => ShowOperationsStatistics();
        void Reload()
        {
            if (closing || IsDisposed) return;
            UpdateStates();
            var rows = CaptureOperationsSnapshot();
            table.Rows.Clear();
            foreach (var r in rows)
                table.Rows.Add(r.Server, r.Process, r.Tcp, r.Cpu, r.Memory, r.Hold,
                    r.CrashReports, r.VerifiedStops, r.FailedStops, r.LastStop);
        }
        reload.Click += (_, _) => Reload();
        dialog.Controls.Add(table);
        dialog.Controls.Add(note);
        dialog.Controls.Add(top);
        Reload();
        dialog.ShowDialog(this);
    }
}
