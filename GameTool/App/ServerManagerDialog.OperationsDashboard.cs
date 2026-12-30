using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Read-only snapshot of managed processes, crash holds and recent reports.</summary>
internal sealed partial class ServerManagerDialog
{
    private sealed class OperationsSnapshot
    {
        public string Server { get; set; } = "";
        public string Process { get; set; } = "";
        public string Observed { get; set; } = "";
        public string Tcp { get; set; } = "";
        public string Redis { get; set; } = "조회 전";
        public string Ttl { get; set; } = "-";
        public string Consistency { get; set; } = "미확인";
        public string RedisKey { get; set; } = "-";
        public string RedisPid { get; set; } = "-";
        public int[] ConfirmedPids { get; set; } = Array.Empty<int>();
        public int[] CandidatePids { get; set; } = Array.Empty<int>();
        public bool ObservationUnknown { get; set; }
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

    private List<OperationsSnapshot> CaptureOperationsSnapshot(bool includeHistory, IReadOnlyDictionary<string, OperationsSnapshot> previous, JsonElement[] shutdowns, JsonElement[] crashes)
    {
        var result = new List<OperationsSnapshot>();
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (row.IsNewRow) continue;
            string server = row.Cells["Name"].Value?.ToString() ?? "";
            if (server.Length == 0) continue;
            var record = new OperationsSnapshot
            {
                Server = server,
                Process = row.Cells["State"].Value?.ToString() ?? "-",
                Observed = row.Cells["Observed"].Value?.ToString() ?? "미확인",
                Tcp = row.Cells["Health"].Value?.ToString() ?? "미점검",
                Cpu = row.Cells["Cpu"].Value?.ToString() ?? "-",
                Memory = row.Cells["Memory"].Value?.ToString() ?? "-",
                Hold = crashHolds.Contains(server) ? "재시작 차단" : "차단 없음",
                CrashReports = crashes.Count(r => string.Equals(ReportServer(r), server, StringComparison.OrdinalIgnoreCase))
            };
            if (processObservations.TryGetValue(server, out var observed))
            {
                record.ConfirmedPids = observed.ConfirmedPids; record.CandidatePids = observed.CandidatePids;
                record.ObservationUnknown = observed.QueryFailed;
            }
            else record.ObservationUnknown = true;
            if (!includeHistory && previous.TryGetValue(server, out var cached))
            {
                record.CrashReports = cached.CrashReports; record.VerifiedStops = cached.VerifiedStops;
                record.FailedStops = cached.FailedStops; record.LastStop = cached.LastStop;
            }
            foreach (var history in shutdowns.Where(r => string.Equals(ReportServer(r), server, StringComparison.OrdinalIgnoreCase)))
            {
                string classification = ClassifyShutdownHistory(history, out _);
                if (classification == "정상 종료") record.VerifiedStops++;
                else record.FailedStops++;
                if (record.LastStop == "기록 없음") record.LastStop = classification;
            }
            result.Add(record);
        }
        // Patch is observed only. Do not add it to the local start/stop ownership table.
        result.Add(ObservePatchServer());
        return result;
    }

    private OperationsSnapshot ObservePatchServer()
    {
        var row = new OperationsSnapshot { Server = "Patch", Process = "관측 전용", Tcp = "포트 미설정",
            Hold = "관리 대상 아님", LastStop = "관리 이력 미집계", Cpu = "-", Memory = "-" };
        if (string.IsNullOrWhiteSpace(projectRoot)) { row.Observed = "저장소 미확인"; row.ObservationUnknown = true; return row; }
        string cfg = configuration.SelectedItem?.ToString() ?? "Release";
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(projectRoot, "GameServer", "Bin", cfg, "Game.PatchServer.exe"),
            Path.Combine(projectRoot, "GameServer", "PatchServer", "Bin", cfg, "Game.PatchServer.exe"),
            Path.Combine(projectRoot, "GameServer", "PatchServer", "Bin", cfg, "net8.0", "Game.PatchServer.exe"),
            Path.Combine(projectRoot, "GameServer", "PatchServer", "Bin", cfg, "net8.0-windows", "Game.PatchServer.exe")
        };
        var confirmed = new List<int>(); var candidates = new List<int>(); var cpus = new List<double?>();
        var memory = new List<double>();
        try
        {
            foreach (var process in Process.GetProcessesByName("Game.PatchServer"))
                using (process)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        string? actual = process.MainModule?.FileName;
                        if (actual == null || !paths.Contains(Path.GetFullPath(actual))) { candidates.Add(process.Id); continue; }
                        confirmed.Add(process.Id);
                        cpus.Add(SampleCpu(process)); memory.Add(process.WorkingSet64 / 1048576.0);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
                    { row.ObservationUnknown = true; }
                }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { row.ObservationUnknown = true; }
        row.ConfirmedPids = confirmed.ToArray(); row.CandidatePids = candidates.ToArray();
        row.Observed = confirmed.Count > 0 ? "경로 확인: " + string.Join(", ", confirmed) : candidates.Count > 0
            ? "경로 미확인 후보: " + string.Join(", ", candidates) : row.ObservationUnknown ? "조회 불가" : "확인된 프로세스 없음";
        if (confirmed.Count > 0) { row.Cpu = cpus.Count == confirmed.Count && cpus.All(x => x.HasValue) ? $"{cpus.Sum(x => x!.Value):F1}" : "미측정"; row.Memory = memory.Count == confirmed.Count ? $"{memory.Sum():F1}" : "미측정"; }
        return row;
    }

    private void ShowOperationsDashboard()
    {
        using var dialog = new Form
        {
            Text = "서버 통합 관제 (읽기 전용)",
            Width = 1380, Height = 650, MinimumSize = new System.Drawing.Size(760, 420),
            StartPosition = FormStartPosition.CenterParent
        };
        var table = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        foreach (var (name, title) in new[]
        {
            ("Server", "서버"), ("Process", "관리 프로세스"),
            ("Observed", "OS 프로세스 (읽기 전용)"), ("Tcp", "TCP 상태"),
            ("RedisKey", "Heartbeat 키"), ("Redis", "Redis TTL 상태"), ("Ttl", "남은 TTL"), ("RedisPid", "Redis PID"), ("Consistency", "상태 비교"),
            ("Cpu", "CPU (%)"), ("Memory", "메모리 (MB)"), ("Hold", "재시작 차단"),
            ("Crashes", "장애 보고서"), ("Verified", "정상 종료"),
            ("Failed", "종료 이상"), ("Last", "최근 종료")
        }) table.Columns.Add(name, title);
        foreach (DataGridViewColumn column in table.Columns) column.Width = 110;
        table.Columns["Observed"]!.Width = 245; table.Columns["Consistency"]!.Width = 270;
        table.Columns["RedisKey"]!.Width = 165; table.Columns["Process"]!.Width = 155;
        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 55, Padding = new Padding(10),
            Text = "최근 최대 300개 종료 이력·장애 보고서를 집계합니다. OS 프로세스는 실행 경로 기반의 읽기 전용 관측값이며 관리 권한을 뜻하지 않습니다. CPU/메모리/TCP는 메인 화면의 마지막 관측값입니다. " +
                   "과거 추이나 DB 저장 무결성을 증명하지 않습니다."
        };
        var reload = new Button { Text = "현재 상태 다시 읽기", AutoSize = true };
        var statistics = new Button { Text = "종료·장애 통계", AutoSize = true };
        var fleet = new Button { Text = "원격 서버 관리 (SSH)", AutoSize = true };
        var redis = new Button { Text = "Redis TTL 상태", AutoSize = true };
        var automatic = new CheckBox { Text = "자동 갱신 (5초 이상)", AutoSize = true, Checked = true, Margin = new System.Windows.Forms.Padding(8, 8, 3, 0) };
        using var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        using var lifetime = new CancellationTokenSource();
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 68, Padding = new Padding(8), WrapContents = true, AutoScroll = true };
        top.Controls.Add(reload);
        top.Controls.Add(statistics);
        top.Controls.Add(fleet);
        top.Controls.Add(redis);
        top.Controls.Add(automatic);
        var incidents = new Button { Text = "통합 오류 분석", AutoSize = true };
        incidents.Click += (_, _) => { if (projectRoot.Length == 0) return; using var window = new IntegratedIncidentDialog(projectRoot); window.ShowDialog(dialog); };
        top.Controls.Add(incidents);
        var database = new Button { Text = "MySQL · Redis 진단", AutoSize = true };
        database.Click += (_, _) => { if (projectRoot.Length == 0) return; using var window = new DatabaseDiagnosticsDialog(projectRoot); window.ShowDialog(dialog); };
        top.Controls.Add(database);
        fleet.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(dialog, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var window = new ServerFleetDialog(projectRoot);
            window.ShowDialog(dialog);
        };
        redis.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(dialog, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var window = new RedisHeartbeatMonitorDialog(projectRoot);
            window.ShowDialog(dialog);
        };
        statistics.Click += (_, _) => ShowOperationsStatistics();
        bool querying = false;
        var previous = new Dictionary<string, OperationsSnapshot>(StringComparer.OrdinalIgnoreCase);
        DateTime? historyAt = null;
        async Task ReloadAsync(bool includeHistory)
        {
            if (querying || dialog.IsDisposed || lifetime.IsCancellationRequested) return;
            querying = true; reload.Enabled = false;
            try
            {
                if (closing || IsDisposed) return;
                UpdateStates();
                await CheckHealthAsync();
                if (dialog.IsDisposed || lifetime.IsCancellationRequested || closing) return;
                var reports = includeHistory
                    ? await Task.Run(() => (Shutdowns: ReadRecentReports(ShutdownHistoryDirectory, 300).ToArray(), Crashes: ReadRecentReports(OperationsCrashDirectory, 300).ToArray()), lifetime.Token)
                    : (Shutdowns: Array.Empty<JsonElement>(), Crashes: Array.Empty<JsonElement>());
                if (dialog.IsDisposed || lifetime.IsCancellationRequested) return;
                var rows = CaptureOperationsSnapshot(includeHistory, previous, reports.Shutdowns, reports.Crashes);
                if (includeHistory) historyAt = DateTime.Now;
                ServerHeartbeatProbe.Snapshot? heartbeat = null;
                string redisError = "";
                try
                {
                    if (projectRoot.Length == 0) throw new DirectoryNotFoundException("프로젝트 경로 없음");
                    heartbeat = await ServerHeartbeatProbe.QueryAsync(projectRoot, lifetime.Token);
                }
                catch (Exception ex) { redisError = ex is OperationCanceledException ? "Redis 응답 시간 초과" : ex.Message; }
                if (dialog.IsDisposed || lifetime.IsCancellationRequested) return;
                if (heartbeat != null) timer.Interval = Math.Max(5000, heartbeat.Settings.RefreshSeconds * 1000);
                table.Rows.Clear();
                foreach (var r in rows)
                {
                    string? key = heartbeat?.Settings.KeyFor(r.Server);
                    r.RedisKey = key ?? "-";
                    var value = heartbeat != null && key != null && heartbeat.Results.TryGetValue(key, out var found) ? found : null;
                    r.Redis = value?.Status ?? (heartbeat == null ? "조회 불가" : "키 미설정");
                    r.Ttl = value?.Ttl ?? "-"; r.RedisPid = value?.Pid ?? "-";
                    bool visible = r.ConfirmedPids.Length > 0 || r.CandidatePids.Length > 0;
                    if (value == null || !value.TtlMilliseconds.HasValue || r.ObservationUnknown) r.Consistency = "판정 보류 (신호 미확인)";
                    else if (!value.LiveTtl) r.Consistency = visible ? "프로세스 관측 / TTL 비유효" : "TTL 비유효 / 로컬 미확인";
                    else if (!visible) r.Consistency = "TTL 유효 / 로컬 프로세스 미확인";
                    else if (!string.Equals(value.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                        r.Consistency = "TTL·프로세스 관측 / 동일 호스트 미확인";
                    else if (!int.TryParse(value.Pid, out int pid) || pid <= 0)
                        r.Consistency = "호스트 일치 / Redis PID 미확인";
                    else if (r.ConfirmedPids.Contains(pid)) r.Consistency = "호스트·PID 신호 일치 (준비 완료 미확정)";
                    else if (r.CandidatePids.Contains(pid)) r.Consistency = "PID 후보 일치 / 경로·Zone 확인 필요";
                    else r.Consistency = "확인 필요: 같은 호스트의 PID 불일치";
                    int rowIndex = table.Rows.Add(r.Server, r.Process, r.Observed, r.Tcp, r.RedisKey, r.Redis, r.Ttl, r.RedisPid, r.Consistency,
                        r.Cpu, r.Memory, r.Hold, r.Server == "Patch" ? "-" : r.CrashReports.ToString(), r.Server == "Patch" ? "-" : r.VerifiedStops.ToString(), r.Server == "Patch" ? "-" : r.FailedStops.ToString(), r.LastStop);
                    table.Rows[rowIndex].Cells["Redis"].Style.ForeColor = value?.Status == "TTL 유효" ? System.Drawing.Color.DarkGreen :
                        value?.Status == "만료 임박" ? System.Drawing.Color.DarkGoldenrod : System.Drawing.Color.Firebrick;
                    previous[r.Server] = r;
                }
                note.Text = $"{DateTime.Now:HH:mm:ss} 관측 | 종료·장애 이력 최대 300건 (수동 조회 {historyAt?.ToString("HH:mm:ss") ?? "-"}) | " +
                    (redisError.Length == 0 ? "프로세스·TCP·TTL은 별개 신호이며 서비스 준비 완료를 뜻하지 않습니다." : "Redis 조회 실패: " + redisError);
            }
            catch (Exception ex) { if (!dialog.IsDisposed && !lifetime.IsCancellationRequested) note.Text = "관제 조회 실패: " + ex.Message; }
            finally { querying = false; if (!dialog.IsDisposed) reload.Enabled = true; }
        }
        reload.Click += async (_, _) => await ReloadAsync(true);
        timer.Tick += async (_, _) => await ReloadAsync(false);
        automatic.CheckedChanged += (_, _) => { if (automatic.Checked) timer.Start(); else { timer.Stop(); note.Text += " | 자동 갱신 정지 (마지막 관측값)"; } };
        dialog.FormClosed += (_, _) => { timer.Stop(); lifetime.Cancel(); };
        dialog.Controls.Add(table);
        dialog.Controls.Add(note);
        dialog.Controls.Add(top);
        dialog.Shown += async (_, _) => { if (automatic.Checked) timer.Start(); await ReloadAsync(true); };
        dialog.ShowDialog(this);
        timer.Stop(); lifetime.Cancel();
    }
}
