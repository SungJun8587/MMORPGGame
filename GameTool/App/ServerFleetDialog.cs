using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

// Windows (PowerShell/Task Scheduler) and Linux (bash/systemd --user) via SSH.
// Remote execution uses a persistent Windows Scheduled Task, not a child of ssh.exe.
internal sealed class ServerFleetDialog : Form
{
    private sealed class FleetConfig
    {
        public List<ServerTarget> Servers { get; set; } = new();
    }
    private sealed class ServerTarget
    {
        public string Name { get; set; } = "";
        public string Os { get; set; } = "windows";
        public string Host { get; set; } = "";
        public string User { get; set; } = "";
        public int Port { get; set; } = 22;
        public string LocalPackageDirectory { get; set; } = "";
        public string RemoteDirectory { get; set; } = "";
        public string RemoteUploadFile { get; set; } = "";
        public string RemoteArchiveFile { get; set; } = "";
        public string Executable { get; set; } = "";
        public string Arguments { get; set; } = "";
        public string TaskName { get; set; } = "";
        // Optional application readiness endpoint; must return HTTP 2xx.
        // Empty means only the process/service state is checked.
        public string ReadinessUrl { get; set; } = "";
    }

    private readonly string root;
    private readonly TextBox configPath = new() { Width = 590 };
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Button redisMonitor = new() { Text = "Redis TTL 모니터", AutoSize = true };
    private readonly Button deploy = new() { Text = "선택 서버 배포", AutoSize = true };
    private readonly Button start = new() { Text = "선택 서버 실행", AutoSize = true };
    private readonly Button stop = new() { Text = "선택 서버 종료", AutoSize = true };
    private readonly Button status = new() { Text = "실행 상태 확인", AutoSize = true };
    private readonly Button reload = new() { Text = "JSON 다시 읽기", AutoSize = true };
    private readonly Button addServer = new() { Text = "서버 추가", AutoSize = true };
    private readonly Button editServer = new() { Text = "서버 수정", AutoSize = true };
    private readonly Button deleteServer = new() { Text = "서버 삭제", AutoSize = true };
    private readonly Button allStatus = new() { Text = "전체 상태 확인", AutoSize = true };
    private readonly Button startAll = new() { Text = "전체 순차 실행", AutoSize = true };
    private readonly Button stopAll = new() { Text = "전체 역순 종료", AutoSize = true };
    private readonly Button cancel = new() { Text = "작업 취소", AutoSize = true, Enabled = false };
    private List<ServerTarget> servers = new();
    private CancellationTokenSource? running;
    private bool closing;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 10000 };

    internal ServerFleetDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "JSON 서버 원격 배포·실행·상태"; Width = 1150; Height = 700;
        MinimumSize = new Size(850, 510); StartPosition = FormStartPosition.CenterParent;
        configPath.Text = Path.Combine(root, "GameTool", "Config", "ServerFleet.json");
        // A compact, full-width command bar: one labeled row per operation family.
        // Avoid GroupBox clipping and nested horizontal scrollbars.
        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 166, ColumnCount = 2, RowCount = 4,
            BackColor = Color.FromArgb(247, 249, 252),
            Padding = new Padding(12, 5, 12, 5),
            Margin = Padding.Empty
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 144F));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 4; i++)
            toolbar.RowStyles.Add(new RowStyle(SizeType.Percent, 25F));

        void AddCommandRow(int index, string heading, params Button[] buttons)
        {
            var headingLabel = new Label
            {
                Text = heading, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(58, 74, 95),
                Padding = new Padding(6, 0, 0, 0)
            };
            var commands = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, AutoScroll = true,
                Padding = new Padding(0, 3, 0, 2), Margin = Padding.Empty
            };
            foreach (var button in buttons)
            {
                button.AutoSize = true;
                button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                button.MinimumSize = new Size(0, 27);
                button.Font = new Font("맑은 고딕", 9F);
                button.Margin = new Padding(0, 0, 8, 0);
                commands.Controls.Add(button);
            }
            toolbar.Controls.Add(headingLabel, 0, index);
            toolbar.Controls.Add(commands, 1, index);
        }

        AddCommandRow(0, "설정 관리", reload, addServer, editServer, deleteServer);
        AddCommandRow(1, "상태 및 모니터링", status, allStatus, redisMonitor);
        AddCommandRow(2, "선택 서버 작업", deploy, start, stop);
        AddCommandRow(3, "전체 서버 작업", startAll, stopAll, cancel);

        var configRow = new Panel { Dock = DockStyle.Top, Height = 36,
            BackColor = Color.FromArgb(247, 249, 252), Padding = new Padding(12, 4, 12, 4) };
        // Match the command toolbar label column (144 px) and its text inset (6 px).
        // The JSON path starts at the same x-coordinate as the command buttons.
        var configLabel = new Label { Text = "서버 설정 JSON", Dock = DockStyle.Left,
            Width = 144, TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("맑은 고딕", 9F, FontStyle.Bold),
            ForeColor = Color.FromArgb(58, 74, 95),
            Padding = new Padding(6, 0, 0, 0) };
        configPath.Dock = DockStyle.Fill;
        configRow.Controls.Add(configPath);
        configRow.Controls.Add(configLabel);
        var notice = new Label { Dock = DockStyle.Top, Height = 50, Padding = new Padding(10, 5, 10, 0),
            Text = "SSH 공개키 인증 필요. Windows는 관리자 권한, Linux는 systemd 사용자 서비스가 필요합니다. " +
                   "상태는 원격 예약 작업/프로세스 기준이며 서비스 준비 완료를 보장하지 않습니다." };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            SplitterDistance = 290, Panel1MinSize = 100, Panel2MinSize = 100 };
        grid.Columns.Add("name", "서버"); grid.Columns.Add("os", "OS"); grid.Columns.Add("host", "호스트");
        grid.Columns.Add("exe", "실행 파일"); grid.Columns.Add("state", "상태");
        split.Panel1.Controls.Add(grid); split.Panel2.Controls.Add(log);
        Controls.Add(split); Controls.Add(notice); Controls.Add(toolbar); Controls.Add(configRow);
        redisMonitor.Click += (_, _) => { using var dialog = new RedisHeartbeatMonitorDialog(root); dialog.ShowDialog(this); };
        reload.Click += (_, _) => LoadConfig();
        deploy.Click += async (_, _) => await RunSelectedAsync("deploy");
        start.Click += async (_, _) => await RunSelectedAsync("start");
        stop.Click += async (_, _) => await RunSelectedAsync("stop");
        status.Click += async (_, _) => await RunSelectedAsync("status");
        cancel.Click += (_, _) => running?.Cancel();
        allStatus.Click += async (_, _) => await RunFleetAsync("status");
        startAll.Click += async (_, _) => await RunFleetAsync("start");
        stopAll.Click += async (_, _) => await RunFleetAsync("stop");
        addServer.Click += (_, _) => EditTarget(-1);
        editServer.Click += (_, _) => EditTarget(SelectedIndex());
        deleteServer.Click += (_, _) => DeleteTarget();
        timer.Tick += async (_, _) => { if (running == null && Visible && grid.SelectedRows.Count > 0) await RunSelectedAsync("status", true); };
        Shown += (_, _) => { LoadConfig(); timer.Start(); };
        FormClosing += (_, e) => { if (running != null) { closing = true; e.Cancel = true; running.Cancel(); } else timer.Stop(); };
        StudioTheme.Apply(this);
    }

    private void Write(string message)
    {
        if (IsDisposed) return;
        log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }
    private static bool ValidIdentifier(string s) => Regex.IsMatch(s, @"\A[a-zA-Z0-9_.-]{1,80}\z");
    private static bool ValidHost(string s) => Regex.IsMatch(s, @"\A[a-zA-Z0-9_.:-]{1,253}\z") && !s.StartsWith("-", StringComparison.Ordinal);
    private static bool Linux(ServerTarget t) => t.Os.Equals("linux", StringComparison.OrdinalIgnoreCase);
    private static bool ValidLinuxPath(string s) => s.StartsWith("/", StringComparison.Ordinal) &&
        !s.Contains("..", StringComparison.Ordinal) &&
        Regex.IsMatch(s, @"\A/[a-zA-Z0-9_./-]+\z") && !s.StartsWith("-", StringComparison.Ordinal);
    private static bool ValidWindowsPath(string s) => Regex.IsMatch(s, @"\A[A-Za-z]:\\[^""<>|?*\r\n]+\z");
    private static bool ValidRelativeExe(string s) => !string.IsNullOrWhiteSpace(s) &&
        !Path.IsPathRooted(s) && !s.Contains(':') && !s.Split('\\', '/').Any(x => x == ".." || x == ".") &&
        s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && s.IndexOfAny(new[] { '"', '\r', '\n' }) < 0;
    private static void Validate(ServerTarget t)
    {
        if (!ValidIdentifier(t.Name) || !ValidHost(t.Host) || !ValidIdentifier(t.User) ||
            t.Port < 1 || t.Port > 65535 || !ValidIdentifier(t.TaskName))
            throw new InvalidDataException("서버 이름/호스트/계정/포트/작업 이름이 잘못되었습니다.");
        if (t.Os != "windows" && t.Os != "linux")
            throw new InvalidDataException("os는 windows 또는 linux여야 합니다.");
        if (!(Linux(t) ? ValidLinuxPath(t.RemoteDirectory) && ValidLinuxPath(t.RemoteArchiveFile) :
                ValidWindowsPath(t.RemoteDirectory) && ValidWindowsPath(t.RemoteArchiveFile)) ||
            !(Linux(t) ? Regex.IsMatch(t.Executable, @"\A[a-zA-Z0-9_.-]+\z") : ValidRelativeExe(t.Executable)) ||
            t.Arguments.Contains('\r') || t.Arguments.Contains('\n'))
            throw new InvalidDataException("원격 경로, 실행 파일 또는 인수가 잘못되었습니다.");
        // SCP path is intentionally explicit because Windows OpenSSH SFTP path mappings differ.
        if (string.IsNullOrWhiteSpace(t.RemoteUploadFile) || t.RemoteUploadFile.Contains('\r') ||
            t.RemoteUploadFile.Contains('\n') || t.RemoteUploadFile.StartsWith("-", StringComparison.Ordinal) ||
            t.RemoteUploadFile.Contains('"') || t.RemoteUploadFile.Contains('\''))
            throw new InvalidDataException("RemoteUploadFile은 SSH/SCP가 허용하는 원격 경로여야 합니다.");
        if (Linux(t) && t.RemoteUploadFile != t.RemoteArchiveFile)
            throw new InvalidDataException("Linux에서는 remoteUploadFile과 remoteArchiveFile이 같아야 합니다.");
        string rootPath = Linux(t) ? t.RemoteDirectory.TrimEnd('/') + "/" :
            Path.GetFullPath(t.RemoteDirectory).TrimEnd('\\') + "\\";
        string archivePath = Linux(t) ? t.RemoteArchiveFile : Path.GetFullPath(t.RemoteArchiveFile);
        if (archivePath.StartsWith(rootPath, Linux(t) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("배포 ZIP은 배포 디렉터리 밖에 두어야 합니다.");
    }
    private void LoadConfig()
    {
        if (running != null) return;
        try
        {
            string path = Path.GetFullPath(configPath.Text.Trim());
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var config = JsonSerializer.Deserialize<FleetConfig>(File.ReadAllText(path), options)
                ?? throw new InvalidDataException("빈 JSON입니다.");
            if (config.Servers == null) throw new InvalidDataException("servers 배열이 없습니다.");
            foreach (var t in config.Servers)
            {
                if (t == null) throw new InvalidDataException("null 서버 항목이 있습니다.");
                Validate(t);
            }
            if (config.Servers.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != config.Servers.Count)
                throw new InvalidDataException("서버 이름이 중복되었습니다.");
            servers = config.Servers;
            grid.Rows.Clear();
            foreach (var t in servers) grid.Rows.Add(t.Name, t.Os, t.Host, t.Executable, "확인 전");
            Write($"설정 로드: {servers.Count}개 서버");
        }
        catch (Exception ex) { Write("JSON 로드 실패: " + ex.Message); MessageBox.Show(this, ex.Message, "서버 설정 오류"); }
    }

    private int SelectedIndex() => grid.SelectedRows.Count == 1 ? grid.SelectedRows[0].Index : -1;

    private void SaveConfig(List<ServerTarget> updated)
    {
        foreach (var target in updated) Validate(target);
        if (updated.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != updated.Count)
            throw new InvalidDataException("서버 이름이 중복되었습니다.");
        string path = Path.GetFullPath(configPath.Text.Trim());
        string directory = Path.GetDirectoryName(path) ?? throw new InvalidDataException("설정 경로 오류");
        Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new FleetConfig { Servers = updated }, options), new UTF8Encoding(false));
            // Do not overwrite the only working configuration until the new JSON parses.
            using (var document = JsonDocument.Parse(File.ReadAllText(temp)))
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("JSON 검증 실패");
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        LoadConfig();
    }

    private void EditTarget(int index)
    {
        if (running != null) return;
        if (index < -1 || index >= servers.Count) return;
        var target = index < 0 ? new ServerTarget() : JsonSerializer.Deserialize<ServerTarget>(JsonSerializer.Serialize(servers[index]))!;
        using var dialog = new Form { Text = index < 0 ? "서버 추가" : "서버 수정", Width = 670, Height = 660,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var editor = new PropertyGrid { Dock = DockStyle.Fill, SelectedObject = target, HelpVisible = true,
            ToolbarVisible = false, PropertySort = PropertySort.CategorizedAlphabetical };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Text = "저장", Width = 95, DialogResult = DialogResult.None };
        var close = new Button { Text = "취소", Width = 95, DialogResult = DialogResult.Cancel };
        actions.Controls.Add(save); actions.Controls.Add(close);
        dialog.Controls.Add(editor); dialog.Controls.Add(actions);
        dialog.CancelButton = close;
        save.Click += (_, _) =>
        {
            try
            {
                editor.Focus(); // Commit the currently edited property before validation.
                Validate(target);
                var updated = new List<ServerTarget>(servers);
                if (index < 0) updated.Add(target); else updated[index] = target;
                SaveConfig(updated);
                dialog.DialogResult = DialogResult.OK;
                dialog.Close();
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "설정 저장 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        dialog.ShowDialog(this);
    }

    private void DeleteTarget()
    {
        if (running != null) return;
        int index = SelectedIndex();
        if (index < 0 || index >= servers.Count) return;
        if (MessageBox.Show(this, $"{servers[index].Name} 서버 설정을 삭제하시겠습니까?\n원격 서버는 삭제되지 않습니다.",
            "서버 설정 삭제", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try
        {
            var updated = new List<ServerTarget>(servers);
            updated.RemoveAt(index);
            SaveConfig(updated);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "설정 삭제 실패", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private async Task RunSelectedAsync(string action, bool silent = false)
    {
        if (running != null || grid.SelectedRows.Count != 1) return;
        int index = grid.SelectedRows[0].Index;
        if (index < 0 || index >= servers.Count) return;
        var t = servers[index];
        if (!silent && action != "status" && MessageBox.Show(this,
            $"{t.Name} ({t.User}@{t.Host})에서 {action} 작업을 수행하시겠습니까?",
            "원격 작업 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        running = new CancellationTokenSource();
        deploy.Enabled = start.Enabled = stop.Enabled = reload.Enabled = status.Enabled = false;
        addServer.Enabled = editServer.Enabled = deleteServer.Enabled = false;
        allStatus.Enabled = startAll.Enabled = stopAll.Enabled = false;
        cancel.Enabled = true;
        try
        {
            string result = action switch
            {
                "deploy" => await DeployAsync(t, running.Token),
                "start" => await RemoteAsync(t, Linux(t) ? LinuxServiceScript(t, "start") : StartScript(t), running.Token),
                "stop" => await RemoteAsync(t, Linux(t) ? LinuxServiceScript(t, "stop") : StopScript(t), running.Token),
                _ => await RemoteAsync(t, Linux(t) ? LinuxServiceScript(t, "status") : StatusScript(t), running.Token)
            };
            if (!silent || action != "status") Write($"{t.Name} {action}: {result.Trim()}");
            grid.Rows[index].Cells[4].Value = action == "status" ? result.Trim() : "재확인 필요";
        }
        catch (OperationCanceledException) { if (!silent) Write("취소됨 (원격 작업은 이미 진행되었을 수 있습니다)."); }
        catch (Exception ex) { grid.Rows[index].Cells[4].Value = "확인 실패"; if (!silent) Write($"{t.Name}: {ex.Message}"); }
        finally
        {
            running.Dispose(); running = null;
            if (closing)
            {
                BeginInvoke(new Action(Close));
            }
            else
            {
                deploy.Enabled = start.Enabled = stop.Enabled = reload.Enabled = status.Enabled = true;
                addServer.Enabled = editServer.Enabled = deleteServer.Enabled = true;
                allStatus.Enabled = startAll.Enabled = stopAll.Enabled = true;
                cancel.Enabled = false;
            }
        }
    }

    // A running process is not the same as application-level readiness.
    // This check only gates on a verified service/process state.
    private static bool IsRunningStatus(ServerTarget target, string status)
    {
        if (Linux(target))
        {
            return status.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(line => line.TrimStart().StartsWith("STATE=active PID=", StringComparison.Ordinal) &&
                    long.TryParse(line.Substring(line.IndexOf("PID=", StringComparison.Ordinal) + 4).Trim(),
                        out long pid) && pid > 0);
        }
        return status.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(line => line.TrimStart().StartsWith("RUNNING PID=", StringComparison.Ordinal) &&
                line.Substring(line.IndexOf("PID=", StringComparison.Ordinal) + 4).Trim()
                    .Split(',').Any(part => long.TryParse(part.Trim(), out long pid) && pid > 0));
    }

    private static async Task<bool> CheckReadinessAsync(ServerTarget target, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(target.ReadinessUrl)) return true;
        if (!Uri.TryCreate(target.ReadinessUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("ReadinessUrl은 인증 정보가 없는 HTTP(S) 절대 주소여야 합니다.");

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (HttpRequestException) { return false; }
    }

    private async Task<string> WaitForRunningAsync(ServerTarget target, CancellationToken token)
    {
        const int maxAttempts = 12; // Approximately one minute, plus SSH command duration.
        string lastStatus = "UNKNOWN";
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                lastStatus = await RemoteAsync(target,
                    Linux(target) ? LinuxServiceScript(target, "status") : StatusScript(target), token);
                if (IsRunningStatus(target, lastStatus))
                {
                    if (await CheckReadinessAsync(target, token))
                        return lastStatus + (string.IsNullOrWhiteSpace(target.ReadinessUrl)
                            ? " (프로세스 실행 확인; 애플리케이션 준비 상태 미검증)"
                            : " (HTTP 준비 상태 확인)");
                    lastStatus = "프로세스 실행 중, HTTP 준비 상태 대기";
                }
                if (lastStatus.Contains("NOT_INSTALLED", StringComparison.Ordinal))
                    throw new IOException("서비스 또는 작업이 등록되지 않았습니다.");
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException ex)
            {
                lastStatus = "상태 확인 오류: " + ex.Message;
            }
            if (attempt < maxAttempts) await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(5), token);
        }
        throw new TimeoutException("서버 프로세스 실행 확인 시간 초과: " + lastStatus);
    }

    // Order in JSON is the startup dependency order (e.g. Account, Gateway, Zone).
    // Shutdown uses reverse order. Fail fast for mutating operations.
    private async Task RunFleetAsync(string action)
    {
        if (running != null || servers.Count == 0) return;
        if (action != "status" &&
            MessageBox.Show(this,
                $"JSON 순서 기준 {servers.Count}개 서버를 {(action == "start" ? "순차 실행" : "역순 종료")}하시겠습니까?\\n" +
                "실행 시 프로세스 확인 후 다음 서버로 진행합니다. 프로세스 실행은 애플리케이션 준비 완료를 의미하지 않습니다.",
                "전체 서버 작업 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        running = new CancellationTokenSource();
        var token = running.Token;
        deploy.Enabled = start.Enabled = stop.Enabled = reload.Enabled = status.Enabled = false;
        addServer.Enabled = editServer.Enabled = deleteServer.Enabled = false;
        allStatus.Enabled = startAll.Enabled = stopAll.Enabled = false;
        cancel.Enabled = true;
        try
        {
            var indices = Enumerable.Range(0, servers.Count);
            if (action == "stop") indices = indices.Reverse();
            int success = 0;
            foreach (int i in indices)
            {
                token.ThrowIfCancellationRequested();
                var t = servers[i];
                grid.Rows[i].Cells[4].Value = "확인 중";
                try
                {
                    string result = await RemoteAsync(t, Linux(t)
                        ? LinuxServiceScript(t, action)
                        : action == "start" ? StartScript(t)
                        : action == "stop" ? StopScript(t) : StatusScript(t), token);
                    if (action == "start")
                    {
                        Write($"{t.Name} 실행 요청: {result.Trim()}");
                        result = await WaitForRunningAsync(t, token);
                    }
                    grid.Rows[i].Cells[4].Value = result.Trim();
                    Write($"{t.Name} {action}: {result.Trim()}");
                    success++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    grid.Rows[i].Cells[4].Value = "실패";
                    Write($"{t.Name} {action} 실패: {ex.Message}");
                    if (action != "status") break;
                }
            }
            Write($"전체 {action} 완료: 성공 {success}/{servers.Count}" +
                (success == servers.Count ? "" : " (실패 또는 중단 포함)"));
        }
        catch (OperationCanceledException)
        {
            Write("전체 작업 취소 요청됨. 이미 전송된 원격 명령은 실행되었을 수 있습니다.");
        }
        finally
        {
            running.Dispose();
            running = null;
            if (closing)
            {
                BeginInvoke(new Action(Close));
            }
            else
            {
                deploy.Enabled = start.Enabled = stop.Enabled = reload.Enabled = status.Enabled = true;
                addServer.Enabled = editServer.Enabled = deleteServer.Enabled = true;
                allStatus.Enabled = startAll.Enabled = stopAll.Enabled = true;
                cancel.Enabled = false;
            }
        }
    }

    private static string ShellQuote(string s) => "'" + s.Replace("'", "'\"'\"'") + "'";
    // Linux services must be provisioned once as user-level systemd units.
    // This tool never grants sudo privileges or creates privileged services.
    private static string LinuxServiceScript(ServerTarget t, string action)
    {
        string unit = ShellQuote("gametool-" + t.TaskName + ".service");
        if (action == "status")
            return "set -e\nunit=" + unit + "\n" +
                "if ! systemctl --user cat \"$unit\" >/dev/null 2>&1; then echo NOT_INSTALLED; exit 0; fi\n" +
                "state=$(systemctl --user is-active \"$unit\" || true)\n" +
                "pid=$(systemctl --user show -p MainPID --value \"$unit\")\n" +
                "echo STATE=$state PID=$pid\n";
        return "set -e\nunit=" + unit + "\n" +
            "systemctl --user " + action + " \"$unit\"\n" +
            "echo " + (action == "start" ? "LAUNCH_REQUESTED" : "STOP_REQUESTED") + "\n";
    }
    private static string LinuxDeployScript(ServerTarget t)
    {
        string dir = ShellQuote(t.RemoteDirectory);
        string archive = ShellQuote(t.RemoteArchiveFile);
        string exe = ShellQuote(t.Executable);
        string unit = ShellQuote("gametool-" + t.TaskName + ".service");
        return "set -euo pipefail\n" +
            "target=" + dir + "\narchive=" + archive + "\nexe=" + exe + "\nunit=" + unit + "\n" +
            "if [ $(systemctl --user is-active \"$unit\" 2>/dev/null || true) = active ]; then echo 'Stop server before deploying' >&2; exit 1; fi\n" +
            "test -f \"$archive\" || { echo 'Uploaded ZIP not found' >&2; exit 1; }\n" +
            "staging=$(mktemp -d \"${target}.new.XXXXXXXX\")\n" +
            "backup=\"${target}.previous.$(date +%s).$$\"\n" +
            "trap 'rm -rf -- \"$staging\"' EXIT\n" +
            "unzip -q -- \"$archive\" -d \"$staging\"\n" +
            "test -f \"$staging/$exe\" || { echo 'Missing executable in ZIP' >&2; exit 1; }\n" +
            "if [ -e \"$target\" ]; then mv -- \"$target\" \"$backup\"; had=1; else had=0; fi\n" +
            "if ! mv -- \"$staging\" \"$target\"; then\n" +
            "  if [ \"$had\" = 1 ]; then mv -- \"$backup\" \"$target\"; fi\n" +
            "  exit 1\nfi\n" +
            "echo DEPLOYED previous=$backup\n";
    }
    private static string Ps(string s) => "'" + s.Replace("'", "''") + "'";
    private static string Task(ServerTarget t) => Ps("GameTool-" + t.TaskName);
    private static string Exe(ServerTarget t) => Ps(Path.Combine(t.RemoteDirectory, t.Executable.Replace('/', '\\')));
    private static string StatusScript(ServerTarget t) => $@"
$ErrorActionPreference='Stop'
$n={Task(t)}
$task=Get-ScheduledTask -TaskName $n -ErrorAction SilentlyContinue
if ($null -eq $task) {{ 'NOT_INSTALLED'; exit 0 }}
$info=Get-ScheduledTaskInfo -TaskName $n
$exe={Exe(t)}
$processes=@(Get-CimInstance Win32_Process | Where-Object {{ $_.ExecutablePath -eq $exe }})
if ($processes.Count -gt 0) {{ 'RUNNING PID=' + (($processes | ForEach-Object ProcessId) -join ',') }}
elseif ($task.State -eq 'Running') {{ 'TASK_RUNNING_PROCESS_UNCONFIRMED' }}
else {{ 'STOPPED task=' + $task.State + ' lastResult=' + $info.LastTaskResult }}";
    private static string StartScript(ServerTarget t) => $@"
$ErrorActionPreference='Stop'
$n={Task(t)}
$exe={Exe(t)}
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) {{ throw 'Executable not found' }}
$task=Get-ScheduledTask -TaskName $n -ErrorAction SilentlyContinue
if ($task -and $task.State -eq 'Running') {{ 'ALREADY_RUNNING'; exit 0 }}
$act=New-ScheduledTaskAction -Execute $exe -Argument {Ps(t.Arguments)} -WorkingDirectory {Ps(t.RemoteDirectory)}
$principal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $n -Action $act -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName $n
'LAUNCH_REQUESTED (check status separately)'";
    private static string StopScript(ServerTarget t) => $@"
$ErrorActionPreference='Stop'
$n={Task(t)}
$task=Get-ScheduledTask -TaskName $n -ErrorAction SilentlyContinue
if ($null -eq $task) {{ throw 'Task not installed' }}
Stop-ScheduledTask -TaskName $n
'STOP_REQUESTED (check status separately)'";
    private static string DeployScript(ServerTarget t) => $@"
$ErrorActionPreference='Stop'
$target={Ps(t.RemoteDirectory)}
$archive={Ps(t.RemoteArchiveFile)}
$exe={Exe(t)}
$n={Task(t)}
$task=Get-ScheduledTask -TaskName $n -ErrorAction SilentlyContinue
if ($task -and $task.State -eq 'Running') {{ throw 'Stop server before deploying' }}
if (@(Get-CimInstance Win32_Process | Where-Object {{ $_.ExecutablePath -eq $exe }}).Count -gt 0) {{ throw 'Server process is running' }}
if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {{ throw 'Uploaded ZIP not found' }}
$staging=$target+'.new-'+[guid]::NewGuid().ToString('N')
$backup=$target+'.previous-'+[guid]::NewGuid().ToString('N')
try {{
  Expand-Archive -LiteralPath $archive -DestinationPath $staging -Force
  $relative={Ps(t.Executable.Replace('/', '\\'))}
  if (!(Test-Path -LiteralPath (Join-Path $staging $relative) -PathType Leaf)) {{ throw 'Missing executable in ZIP' }}
  $hadTarget=Test-Path -LiteralPath $target
  if ($hadTarget) {{ Move-Item -LiteralPath $target -Destination $backup -ErrorAction Stop }}
  try {{ Move-Item -LiteralPath $staging -Destination $target -ErrorAction Stop }}
  catch {{ if ($hadTarget) {{ Move-Item -LiteralPath $backup -Destination $target -ErrorAction Stop }}; throw }}
  'DEPLOYED; previous=' + $(if ($hadTarget) {{ $backup }} else {{ '(none)' }})
}} finally {{
  if (Test-Path -LiteralPath $staging) {{ Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }}
}}";

    private async Task<string> DeployAsync(ServerTarget t, CancellationToken token)
    {
        string local = Path.GetFullPath(Path.IsPathRooted(t.LocalPackageDirectory) ?
            t.LocalPackageDirectory : Path.Combine(root, t.LocalPackageDirectory));
        if (!Directory.Exists(local)) throw new DirectoryNotFoundException(local);
        if (local.Equals(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("저장소 전체는 배포할 수 없습니다.");
        if (!File.Exists(Path.Combine(local, t.Executable.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar))))
            throw new FileNotFoundException("배포 패키지에서 실행 파일을 찾을 수 없습니다.");
        string zip = Path.Combine(Path.GetTempPath(), "gametool-fleet-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await System.Threading.Tasks.Task.Run(() => ZipFile.CreateFromDirectory(local, zip, CompressionLevel.Optimal, false), token);
            string destination = $"{t.User}@{t.Host}:{t.RemoteUploadFile}";
            await RunProcessAsync("scp", new[] { "-B", "-P", t.Port.ToString(), "-o", "BatchMode=yes",
                "-o", "StrictHostKeyChecking=yes", "--", zip, destination }, token);
            return await RemoteAsync(t, Linux(t) ? LinuxDeployScript(t) : DeployScript(t), token);
        }
        finally { try { File.Delete(zip); } catch (IOException) { } }
    }
    private async Task<string> RemoteAsync(ServerTarget t, string script, CancellationToken token)
    {
        string encoded = Convert.ToBase64String((Linux(t) ? Encoding.UTF8 : Encoding.Unicode).GetBytes(script));
        string command = Linux(t)
            ? "printf %s " + ShellQuote(encoded) + " | base64 -d | bash"
            : "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + encoded;
        return await RunProcessAsync("ssh", new[] { "-T", "-p", t.Port.ToString(),
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "ConnectTimeout=10",
            $"{t.User}@{t.Host}", command }, token);
    }
    private static async Task<string> RunProcessAsync(string exe, IEnumerable<string> args, CancellationToken token)
    {
        using var p = new Process();
        p.StartInfo = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) p.StartInfo.ArgumentList.Add(arg);
        if (!p.Start()) throw new IOException("프로세스를 시작하지 못했습니다: " + exe);
        try
        {
            Task<string> stdout = p.StandardOutput.ReadToEndAsync();
            Task<string> stderr = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync(token);
            string output = await stdout;
            string errors = await stderr;
            if (p.ExitCode != 0) throw new IOException(exe + " exit=" + p.ExitCode + " " + errors.Trim());
            return output.Trim();
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }
}
