using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only shutdown history storage, classification and viewer.</summary>
internal sealed partial class ServerManagerDialog
{
    // Fail closed on missing, malformed, or incomplete server-reported save diagnostics.
    // This validates the shutdown report, not independent database durability.
    // History is written only for processes whose termination was actually verified.
    // Each record is a separate file; a failure to write history never authorizes restart.
    private static string ShutdownHistoryDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MMORPGGame", "GameTool", "ShutdownHistory");

    private void RecordShutdownHistory(string key, Process process, bool verified)
    {
        try
        {
            Directory.CreateDirectory(ShutdownHistoryDirectory);
            int? exitCode = null;
            try { exitCode = process.ExitCode; } catch { }
            string? receiptJson = null;
            if (shutdownReceipts.TryGetValue(key, out var path) && File.Exists(path))
            {
                // Limit persisted input and validate JSON before saving it.
                var file = new FileInfo(path);
                if (file.Length <= 256 * 1024)
                {
                    try
                    {
                        string candidate = File.ReadAllText(path);
                        using var doc = System.Text.Json.JsonDocument.Parse(candidate);
                        receiptJson = doc.RootElement.GetRawText();
                    }
                    catch (Exception ex)
                    {
                        // A damaged receipt must not suppress the failed-shutdown history entry.
                        Log($"{key}: 종료 영수증을 이력에 첨부하지 못했습니다: {ex.Message}");
                    }
                }
            }
            var entry = new
            {
                schemaVersion = 1,
                server = key,
                processId = process.Id,
                observedUtc = DateTime.UtcNow,
                exitCode,
                verified,
                receipt = receiptJson == null ? (System.Text.Json.JsonElement?)null : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(receiptJson)
            };
            string filename = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff") + "_" + Guid.NewGuid().ToString("N") + ".json";
            File.WriteAllText(Path.Combine(ShutdownHistoryDirectory, filename),
                System.Text.Json.JsonSerializer.Serialize(entry, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log($"{key}: 종료 이력 저장 실패: {ex.Message}"); }
    }

    internal static string ClassifyShutdownHistory(System.Text.Json.JsonElement root, out string detail)
    {
        detail = "";
        // Inspect diagnostics before the overall verified flag: otherwise a failed
        // save barrier is incorrectly displayed as a generic shutdown failure.
        string server = root.TryGetProperty("server", out var serverValue) ? serverValue.ToString() : "";
        bool verified = root.TryGetProperty("verified", out var flag) &&
            flag.ValueKind == System.Text.Json.JsonValueKind.True;
        if (!root.TryGetProperty("receipt", out var receipt) || receipt.ValueKind != System.Text.Json.JsonValueKind.Object)
        { detail = "종료 영수증 없음"; return "진단 누락"; }
        // Account does not expose a persistence diagnostic payload.
        if (server == "Account")
        {
            detail = verified ? "호스트 종료 검증 통과 (저장 무결성 별도 검증 필요)" : "종료 검증 실패";
            return verified ? "정상 종료" : "종료 실패";
        }
        if (!receipt.TryGetProperty("diagnostics", out var diagnostics) || diagnostics.ValueKind != System.Text.Json.JsonValueKind.Object)
        { detail = "저장 진단 없음"; return "진단 누락"; }
        if (!diagnostics.TryGetProperty("available", out var available) || available.ValueKind != System.Text.Json.JsonValueKind.True)
        { detail = "저장 진단 사용 불가"; return "진단 누락"; }
        bool isGateway = server == "Gateway";
        bool isZone = server.StartsWith("Zone ", StringComparison.Ordinal);
        if (!isGateway && !isZone)
        { detail = "알 수 없는 서버 유형"; return "진단 누락"; }
        string[] requiredBoolean = isGateway ? new[] { "flushSucceeded" } : new[] { "saveBarrierCompleted" };
        string[] requiredZero = isGateway
            ? new[] { "pendingAfterFlush", "droppedAfterFlush" }
            : new[] { "awaitingAckAtStop", "dirtyAtStop", "shutdownAckTimeouts", "shutdownSendFailures" };
        foreach (string field in requiredBoolean)
            if (!diagnostics.TryGetProperty(field, out var value) ||
                (value.ValueKind != System.Text.Json.JsonValueKind.True && value.ValueKind != System.Text.Json.JsonValueKind.False))
            { detail = field + " 누락 또는 형식 오류"; return "진단 누락"; }
        foreach (string field in requiredZero)
            if (!diagnostics.TryGetProperty(field, out var value) ||
                value.ValueKind != System.Text.Json.JsonValueKind.Number || !value.TryGetInt64(out _))
            { detail = field + " 누락 또는 형식 오류"; return "진단 누락"; }
        static bool Positive(System.Text.Json.JsonElement d, string name)
            => d.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number &&
               v.TryGetInt64(out long n) && n > 0;
        if (Positive(diagnostics, "shutdownAckTimeouts"))
        { detail = "종료 중 저장 ACK 타임아웃"; return "ACK 타임아웃"; }
        if (Positive(diagnostics, "shutdownSendFailures"))
        { detail = "종료 중 저장 전송 실패"; return "저장 실패"; }
        foreach (string field in new[] { "pendingAfterFlush", "droppedAfterFlush", "awaitingAckAtStop", "dirtyAtStop" })
            if (Positive(diagnostics, field))
            { detail = field + " 잔여 건수 발생"; return "저장 실패"; }
        foreach (string field in new[] { "flushSucceeded", "saveBarrierCompleted" })
            if (diagnostics.TryGetProperty(field, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.False)
            { detail = field + " 실패"; return "저장 실패"; }
        if (!verified)
        { detail = "종료 검증 실패 또는 필수 진단 값 누락"; return "종료 실패"; }
        detail = "서버 종료 검증 통과 (보고된 진단 기준)";
        return "정상 종료";
    }

    private void ShowShutdownHistory()
    {
        using var dialog = new Form { Text = "서버 종료 이력 (읽기 전용)", Width = 1080, Height = 640, StartPosition = FormStartPosition.CenterParent };
        var table = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
        table.Columns.Add("Time", "확인 시각 (UTC)");
        table.Columns.Add("Server", "서버");
        table.Columns.Add("Pid", "PID");
        table.Columns.Add("Status", "종료 분류");
        table.Columns.Add("Exit", "종료 코드");
        table.Columns.Add("Duration", "종료 훅 (ms)");
        table.Columns.Add("Reason", "진단 결과");
        var detail = new TextBox { Dock = DockStyle.Bottom, Height = 190, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Both, WordWrap = false };
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, FlowDirection = FlowDirection.LeftToRight };
        var filter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
        filter.Items.AddRange(new object[] { "전체", "정상 종료", "저장 실패", "ACK 타임아웃", "종료 실패", "진단 누락" });
        filter.SelectedIndex = 0;
        var refreshHistory = new Button { Text = "새로고침", AutoSize = true };
        var summary = new Label { AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
        toolbar.Controls.Add(filter); toolbar.Controls.Add(refreshHistory); toolbar.Controls.Add(summary);
        void LoadHistory()
        {
            table.Rows.Clear(); detail.Clear();
            if (!Directory.Exists(ShutdownHistoryDirectory)) { summary.Text = "이력 없음"; return; }
            int loaded = 0, skipped = 0;
            foreach (string path in Directory.EnumerateFiles(ShutdownHistoryDirectory, "*.json")
                         .OrderByDescending(x => x, StringComparer.Ordinal).Take(300))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > 256 * 1024) { skipped++; continue; }
                    string raw = File.ReadAllText(path);
                    using var doc = System.Text.Json.JsonDocument.Parse(raw);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != System.Text.Json.JsonValueKind.Number || !version.TryGetInt32(out int schema) || schema != 1) { skipped++; continue; }
                    string status = ClassifyShutdownHistory(root, out string reason);
                    if (filter.SelectedIndex > 0 && status != filter.SelectedItem?.ToString()) continue;
                    string duration = "-";
                    if (root.TryGetProperty("receipt", out var receipt) && receipt.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        receipt.TryGetProperty("hooks", out var hooks) && hooks.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        long total = 0; bool any = false;
                        foreach (var hook in hooks.EnumerateArray())
                            if (hook.ValueKind == System.Text.Json.JsonValueKind.Object && hook.TryGetProperty("elapsedMs", out var elapsed) && elapsed.TryGetInt64(out long ms))
                            { total += ms; any = true; }
                        if (any) duration = total.ToString();
                    }
                    int row = table.Rows.Add(
                        root.TryGetProperty("observedUtc", out var at) ? at.ToString() : "-",
                        root.TryGetProperty("server", out var server) ? server.ToString() : "-",
                        root.TryGetProperty("processId", out var pid) ? pid.ToString() : "-",
                        status,
                        root.TryGetProperty("exitCode", out var exit) ? exit.ToString() : "-",
                        duration, reason);
                    table.Rows[row].Tag = raw;
                    loaded++;
                }
                catch { skipped++; }
            }
            summary.Text = $"표시 {loaded}건 / 읽기 실패·제외 {skipped}건 (최근 300개 검사)";
        }
        table.SelectionChanged += (_, _) =>
        {
            detail.Text = table.SelectedRows.Count > 0 ? table.SelectedRows[0].Tag as string ?? "" : "";
        };
        filter.SelectedIndexChanged += (_, _) => LoadHistory();
        refreshHistory.Click += (_, _) => LoadHistory();
        dialog.Controls.Add(table); dialog.Controls.Add(detail); dialog.Controls.Add(toolbar);
        LoadHistory();
        dialog.ShowDialog(this);
    }

}
