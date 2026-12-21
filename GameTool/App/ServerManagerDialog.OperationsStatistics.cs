using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only aggregation of existing shutdown and crash reports. No process-control side effects.</summary>
internal sealed partial class ServerManagerDialog
{
    private sealed class StatisticsBucket
    {
        public string Server { get; set; } = "";
        public string Day { get; set; } = "";
        public int Normal { get; set; }
        public int SaveFailures { get; set; }
        public int AckTimeouts { get; set; }
        public int ShutdownFailures { get; set; }
        public int MissingDiagnostics { get; set; }
        public int Crashes { get; set; }
        public long HookMilliseconds { get; set; }
        public int HookSamples { get; set; }
    }

    private static bool TryReportTime(JsonElement root, string property, out DateTimeOffset utc)
    {
        utc = default;
        return root.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String &&
               DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc);
    }

    private static bool TryHookDuration(JsonElement history, out long milliseconds)
    {
        milliseconds = 0;
        if (!history.TryGetProperty("receipt", out var receipt) || receipt.ValueKind != JsonValueKind.Object ||
            !receipt.TryGetProperty("hooks", out var hooks) || hooks.ValueKind != JsonValueKind.Array)
            return false;
        bool found = false;
        foreach (var hook in hooks.EnumerateArray())
        {
            if (hook.ValueKind != JsonValueKind.Object ||
                !hook.TryGetProperty("elapsedMs", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long elapsed) || elapsed < 0)
                continue;
            if (milliseconds > long.MaxValue - elapsed) return false;
            milliseconds += elapsed;
            found = true;
        }
        return found;
    }

    private static List<StatisticsBucket> BuildOperationsStatistics(int days)
    {
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-days);
        var buckets = new Dictionary<string, StatisticsBucket>(StringComparer.OrdinalIgnoreCase);
        StatisticsBucket Get(string server, DateTimeOffset when)
        {
            string day = when.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string key = server + "\u001f" + day;
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new StatisticsBucket { Server = server, Day = day };
                buckets.Add(key, bucket);
            }
            return bucket;
        }
        foreach (var history in ReadRecentReports(ShutdownHistoryDirectory, 300))
        {
            if (!TryReportTime(history, "observedUtc", out var at) || at < since || at > now) continue;
            string server = ReportServer(history);
            if (string.IsNullOrWhiteSpace(server)) continue;
            var bucket = Get(server, at);
            switch (ClassifyShutdownHistory(history, out _))
            {
                case "정상 종료": bucket.Normal++; break;
                case "저장 실패": bucket.SaveFailures++; break;
                case "ACK 타임아웃": bucket.AckTimeouts++; break;
                case "진단 누락": bucket.MissingDiagnostics++; break;
                default: bucket.ShutdownFailures++; break;
            }
            if (TryHookDuration(history, out long ms) && bucket.HookMilliseconds <= long.MaxValue - ms)
            {
                bucket.HookMilliseconds += ms;
                bucket.HookSamples++;
            }
        }
        foreach (var crash in ReadRecentReports(OperationsCrashDirectory, 300))
        {
            // Crash reports use a different timestamp field from shutdown history.
            if (!TryReportTime(crash, "observedUtc", out var at) &&
                !TryReportTime(crash, "timestampUtc", out at) &&
                !TryReportTime(crash, "utc", out at)) continue;
            if (at < since || at > now) continue;
            string server = ReportServer(crash);
            if (!string.IsNullOrWhiteSpace(server)) Get(server, at).Crashes++;
        }
        return buckets.Values.OrderByDescending(x => x.Day)
            .ThenBy(x => x.Server, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void ShowOperationsStatistics()
    {
        using var dialog = new Form
        {
            Text = "서버 종료·장애 통계 (읽기 전용)", Width = 1140, Height = 640,
            MinimumSize = new System.Drawing.Size(800, 420), StartPosition = FormStartPosition.CenterParent
        };
        var table = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        foreach (var (key, title) in new[]
        {
            ("Day", "날짜 (UTC)"), ("Server", "서버"), ("Normal", "정상 종료"),
            ("Save", "저장 실패"), ("Ack", "ACK 타임아웃"), ("Stop", "종료 실패"),
            ("Missing", "진단 누락"), ("Crash", "장애 보고"), ("Average", "평균 종료 훅 (ms)")
        }) table.Columns.Add(key, title);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(8) };
        var period = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
        period.Items.AddRange(new object[] { "최근 24시간", "최근 7일", "최근 30일" });
        period.SelectedIndex = 1;
        var reload = new Button { Text = "통계 새로고침", AutoSize = true };
        var summary = new Label { AutoSize = true, Padding = new Padding(10, 8, 0, 0) };
        toolbar.Controls.Add(period); toolbar.Controls.Add(reload); toolbar.Controls.Add(summary);
        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 58, Padding = new Padding(10),
            Text = "UTC 날짜별 집계입니다. 종료·장애 기록은 각 폴더의 최근 최대 300개 파일만 읽습니다. " +
                   "파일의 시간 정보가 없거나 잘못된 기록은 제외됩니다. 평균 종료 훅 시간은 측정값이 있는 이력만 사용합니다."
        };
        void Reload()
        {
            int days = period.SelectedIndex switch { 0 => 1, 2 => 30, _ => 7 };
            var buckets = BuildOperationsStatistics(days);
            table.Rows.Clear();
            foreach (var b in buckets)
                table.Rows.Add(b.Day, b.Server, b.Normal, b.SaveFailures, b.AckTimeouts,
                    b.ShutdownFailures, b.MissingDiagnostics, b.Crashes,
                    b.HookSamples > 0 ? (b.HookMilliseconds / b.HookSamples).ToString(CultureInfo.InvariantCulture) : "-");
            summary.Text = $"{buckets.Count}개 날짜·서버 조합 / 종료 {buckets.Sum(b => b.Normal + b.SaveFailures + b.AckTimeouts + b.ShutdownFailures + b.MissingDiagnostics)}건 / 장애 {buckets.Sum(b => b.Crashes)}건";
        }
        period.SelectedIndexChanged += (_, _) => Reload();
        reload.Click += (_, _) => Reload();
        dialog.Controls.Add(table);
        dialog.Controls.Add(note);
        dialog.Controls.Add(toolbar);
        Reload();
        dialog.ShowDialog(this);
    }
}
