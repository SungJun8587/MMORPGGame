using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;
internal sealed class ViewerLaunchDialog : Form
{
    readonly TextBox executable = new() { Dock = DockStyle.Fill };
    readonly Label state = new() { AutoSize = true };
    readonly Label change = new() { AutoSize = true };
    readonly Timer timer = new() { Interval = 1000 };
    readonly string? map;
    string baseline = "";
    Process? client;
    readonly Button launch = new() { Text = "Release 실행", AutoSize = true };
    public ViewerLaunchDialog(string data, string? selectedMap, string? repositoryRoot = null)
    {
        map = selectedMap;
        Text = "GameViewer Release / 변경 감지"; Width = 850; Height = 350;
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(16) };
        for (int i = 0; i < 5; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "GameViewer Release 실행 파일", AutoSize = true }, 0, 0);
        layout.Controls.Add(executable, 0, 1);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var browse = new Button { Text = "EXE 선택", AutoSize = true };
        var acknowledge = new Button { Text = "변경 확인 / 기준 갱신", AutoSize = true };
        buttons.Controls.AddRange(new Control[] { browse, launch, acknowledge });
        layout.Controls.Add(buttons, 0, 2);
        layout.Controls.Add(state, 0, 3); layout.Controls.Add(change, 0, 4);
        layout.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "선택 맵: " + (map ?? "없음") + "\n맵 변경 감지는 알림 전용입니다. 클라이언트는 정상 로그인 절차로 실행되며 선택 존으로 자동 이동하거나 데이터를 재로딩하지 않습니다. 실행 중인 클라이언트는 이 창을 닫아도 종료하지 않습니다." }, 0, 5);
        Controls.Add(layout);
        browse.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "Executable (*.exe)|*.exe", CheckFileExists = true }; if (d.ShowDialog(this) == DialogResult.OK) executable.Text = d.FileName; };
        launch.Click += (_, _) => StartClient();
        acknowledge.Click += (_, _) => { baseline = Stamp(); RefreshState(); };
        timer.Tick += (_, _) => RefreshState();
        try
        {
            if (repositoryRoot != null)
            {
                var settings = ProjectHealthSettingsLoader.Load(repositoryRoot);
                string project = settings.GetTargetDirectory(settings.GetTarget("GameViewer"));
                string[] candidates = { Path.Combine(project, "App", "bin", "Release"), Path.Combine(project, "bin", "Release") };
                executable.Text = candidates.Where(Directory.Exists)
                    .SelectMany(folder => Directory.EnumerateFiles(folder, "GameViewer.App.exe", SearchOption.AllDirectories))
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? "";
            }
            else if (Directory.Exists(data))
                for (DirectoryInfo? d = new DirectoryInfo(data); d != null; d = d.Parent)
                {
                    var release = Path.Combine(d.FullName, "GameViewer", "App", "bin", "Release");
                    if (!Directory.Exists(release)) continue;
                    executable.Text = Directory.EnumerateFiles(release, "GameViewer.App.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? "";
                    break;
                }
        }
        catch (Exception ex) { state.Text = ex.Message; }
        baseline = Stamp(); RefreshState(); timer.Start(); StudioTheme.Apply(this);
    }
    string Stamp()
    {
        if (map == null) return "선택 맵 없음";
        try { var f = new FileInfo(map); return f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : "파일 없음"; }
        catch (Exception ex) { return "검사 오류: " + ex.Message; }
    }
    void RefreshState()
    {
        try { bool active = client != null && !client.HasExited; launch.Enabled = !active; state.Text = active ? $"실행 중: PID {client!.Id}" : client == null ? "실행 대기" : $"종료: {client.ExitCode}"; }
        catch (Exception ex) { state.Text = ex.Message; }
        string current = Stamp(); change.Text = current == baseline ? "맵 상태: " + (map == null ? current : "기준 대비 변경 없음") : "맵 변경 감지: 클라이언트 재실행 또는 기존 로딩 절차로 확인하세요.";
    }
    void StartClient()
    {
        try
        {
            if (client != null && !client.HasExited) return;
            string path = Path.GetFullPath(executable.Text);
            if (!File.Exists(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("실행 파일을 선택하세요.");
            if (MessageBox.Show(this, path + "\n이 실행 파일을 시작하시겠습니까?", "GameViewer", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            client?.Dispose(); client = null;
            client = Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false }) ?? throw new InvalidOperationException("실행 실패");
            RefreshState();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "GameViewer"); }
    }
    protected override void Dispose(bool disposing) { if (disposing) { timer.Stop(); timer.Dispose(); client?.Dispose(); } base.Dispose(disposing); }
}
