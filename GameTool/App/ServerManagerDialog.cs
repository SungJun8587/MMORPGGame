using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT07: manages only processes launched by this dialog. Existing servers are never terminated.</summary>
internal sealed class ServerManagerDialog : Form
{
    private readonly string projectRoot;
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private readonly NumericUpDown zone = new() { Minimum = 1, Maximum = 100, Value = 1, Width = 64 };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 95 };
    private readonly Dictionary<string, Process> owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 1500 };
    private bool closing;

    public ServerManagerDialog(string gameData)
    {
        Text = "게임 서버 관리"; Width = 1050; Height = 680; MinimumSize = new Size(780, 480);
        StartPosition = FormStartPosition.CenterParent;
        projectRoot = FindRoot(gameData) ?? "";
        configuration.Items.AddRange(new object[] { "Release", "Debug" }); configuration.SelectedIndex = 0;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(8), AutoScroll = true };
        var scan = new Button { Text = "경로 검사", AutoSize = true };
        var start = new Button { Text = "선택 서버 실행", AutoSize = true };
        var stop = new Button { Text = "선택 서버 종료", AutoSize = true };
        var stopAll = new Button { Text = "이 창에서 실행한 서버 전체 종료", AutoSize = true };
        bar.Controls.Add(new Label { Text = "구성", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        bar.Controls.Add(configuration);
        bar.Controls.Add(new Label { Text = "Zone", AutoSize = true, Padding = new Padding(8, 6, 0, 0) });
        bar.Controls.Add(zone); bar.Controls.Add(scan); bar.Controls.Add(start); bar.Controls.Add(stop); bar.Controls.Add(stopAll);
        var gatewayAudit = new Button { Text = "Gateway 장애 복구 진단 (읽기 전용)", AutoSize = true };
        bar.Controls.Add(gatewayAudit);
        var packageManager = new Button { Text = "서버 패키지 생성·검증", AutoSize = true };
        bar.Controls.Add(packageManager);
        var operationsAudit = new Button { Text = "GameTool 운영 통합 검사", AutoSize = true };
        bar.Controls.Add(operationsAudit);
        operationsAudit.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new GameToolOperationsAuditDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        packageManager.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new ServerPackageManagerDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        gatewayAudit.Click += (_, _) =>
        {
            if (projectRoot.Length == 0) { MessageBox.Show(this, "프로젝트 루트를 찾지 못했습니다."); return; }
            using var dialog = new GatewayFailoverAuditDialog(projectRoot);
            dialog.ShowDialog(this);
        };
        grid.Columns.Add("Name", "서버"); grid.Columns.Add("Path", "실행 파일"); grid.Columns.Add("State", "이 창에서 실행한 프로세스");
        grid.Columns["Name"]!.FillWeight = 24; grid.Columns["Path"]!.FillWeight = 62; grid.Columns["State"]!.FillWeight = 24;
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 320 };
        split.Panel1.Controls.Add(grid); split.Panel2.Controls.Add(output);
        var header = new Label { Dock = DockStyle.Top, Height = 46, Padding = new Padding(10), Text = "다른 곳에서 실행한 서버는 종료하지 않습니다. 실행 전 서버 설정과 포트 충돌을 확인하세요." };
        Controls.Add(split); Controls.Add(header); Controls.Add(bar);
        scan.Click += (_, _) => Scan();
        configuration.SelectedIndexChanged += (_, _) => Scan();
        zone.ValueChanged += (_, _) => Scan();
        start.Click += (_, _) => StartSelected();
        stop.Click += async (_, _) => await StopSelectedAsync();
        stopAll.Click += async (_, _) => await StopAllAsync();
        refresh.Tick += (_, _) => UpdateStates(); refresh.Start();
        FormClosing += (_, e) =>
        {
            if (owned.Values.Any(p => !HasExited(p)))
            {
                var result = MessageBox.Show(this, "이 창에서 실행한 서버가 남아 있습니다. 창을 닫아도 서버는 실행 상태로 유지됩니다. 계속하시겠습니까?", "서버 실행 중", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (result != DialogResult.Yes) { e.Cancel = true; return; }
            }
            closing = true; refresh.Stop();
        };
        Scan();
    }

    private static string? FindRoot(string gameData)
    {
        foreach (var initial in new[] { gameData, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(initial)) continue;
            var dir = new DirectoryInfo(Path.GetFullPath(initial));
            for (int i = 0; dir != null && i < 9; i++, dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "GameServer")) && Directory.Exists(Path.Combine(dir.FullName, "GameTool"))) return dir.FullName;
        }
        return null;
    }

    private string Executable(string server)
    {
        if (projectRoot.Length == 0) return "프로젝트 루트를 찾지 못했습니다";
        string folder = server switch { "Account" => "AccountServer", "Gateway" => "GatewayServer", _ => "ZoneServer" };
        string exe = server switch { "Account" => "Game.AccountServer.exe", "Gateway" => "Game.GatewayServer.exe", _ => "Game.ZoneServer.exe" };
        string root = Path.Combine(projectRoot, "GameServer", folder);
        string cfg = configuration.SelectedItem?.ToString() ?? "Release";
        string[] candidates = { Path.Combine(root, "Bin", cfg, exe), Path.Combine(root, "bin", cfg, "net8.0", exe), Path.Combine(root, "bin", cfg, "net8.0-windows", exe) };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private string Key(string server) => server == "Zone" ? "Zone " + zone.Value : server;
    private void Scan()
    {
        var selected = grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Cells[0].Value?.ToString() : null;
        grid.Rows.Clear();
        foreach (var server in new[] { "Account", "Gateway", "Zone" })
        {
            var key = Key(server);
            int index = grid.Rows.Add(key, Executable(server), "-");
            if (key == selected) grid.Rows[index].Selected = true;
        }
        UpdateStates();
        if (projectRoot.Length == 0) Log("프로젝트 루트 확인 실패: GameData 또는 실행 폴더가 저장소 내부인지 확인하세요.");
    }

    private void UpdateStates()
    {
        foreach (DataGridViewRow row in grid.Rows)
        {
            var key = row.Cells[0].Value?.ToString() ?? "";
            row.Cells[2].Value = owned.TryGetValue(key, out var process) ? (HasExited(process) ? "종료됨" : $"실행 중 (PID {process.Id})") : "관리 대상 아님";
        }
    }
    private static bool HasExited(Process p) { try { return p.HasExited; } catch { return true; } }
    private void Log(string line)
    {
        if (closing || IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(new Action(() => Log(line))); } catch (InvalidOperationException) { } return; }
        output.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }
    private string? SelectedKey() => grid.SelectedRows.Count == 0 ? null : grid.SelectedRows[0].Cells[0].Value?.ToString();
    private void StartSelected()
    {
        string? key = SelectedKey(); if (key == null) { MessageBox.Show(this, "서버를 선택하세요."); return; }
        if (owned.TryGetValue(key, out var existing) && !HasExited(existing)) { Log($"이미 실행 중: {key}"); return; }
        string server = key.StartsWith("Zone ", StringComparison.Ordinal) ? "Zone" : key;
        string path = Executable(server);
        if (!File.Exists(path)) { MessageBox.Show(this, $"Release/Debug 실행 파일을 찾을 수 없습니다. 먼저 서버를 빌드하세요.\n{path}"); return; }
        try
        {
            var info = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true };
            // Zone command-line parameters vary by server version. Avoid inventing a zone argument.
            if (server == "Zone")
            {
                MessageBox.Show(this, "ZoneServer 실행 인수는 프로젝트 설정에 따라 다릅니다. GT07에서는 임의 인수를 전달하지 않습니다. Zone ID와 서버 설정을 확인하세요.", "Zone 실행 안내", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            var process = Process.Start(info) ?? throw new InvalidOperationException("프로세스 시작 실패");
            owned[key] = process; Log($"실행: {key}, PID={process.Id}, {path}"); UpdateStates();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "서버 실행 오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
    private async Task StopSelectedAsync()
    {
        var key = SelectedKey(); if (key == null || !owned.TryGetValue(key, out var p) || HasExited(p)) { Log("선택한 서버는 이 창에서 실행한 프로세스가 아닙니다."); return; }
        if (MessageBox.Show(this, $"{key} (PID {p.Id}) 종료를 요청하시겠습니까? 저장되지 않은 데이터가 손실될 수 있습니다.", "종료 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        await StopAsync(key, p); UpdateStates();
    }
    private async Task StopAllAsync()
    {
        var live = owned.Where(x => !HasExited(x.Value)).ToArray();
        if (live.Length == 0) { Log("이 창에서 실행한 서버가 없습니다."); return; }
        if (MessageBox.Show(this, $"이 창에서 실행한 {live.Length}개 서버의 종료를 요청하시겠습니까?", "일괄 종료 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        foreach (var entry in live.Reverse()) await StopAsync(entry.Key, entry.Value);
        UpdateStates();
    }
    private async Task StopAsync(string key, Process p)
    {
        try
        {
            if (HasExited(p)) return;
            if (!p.CloseMainWindow()) { Log($"{key}: 정상 종료 신호를 보낼 콘솔 창을 찾지 못했습니다. 강제 종료하지 않았습니다."); return; }
            if (await Task.Run(() => p.WaitForExit(5000))) Log($"{key}: 정상 종료됨");
            else Log($"{key}: 5초 내 종료되지 않았습니다. 강제 종료하지 않았습니다.");
        }
        catch (Exception ex) { Log($"{key}: 종료 실패: {ex.Message}"); }
    }
}
