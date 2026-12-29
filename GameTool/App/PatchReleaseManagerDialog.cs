using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT53: signed release creation and conservative package verification.</summary>
internal sealed class PatchReleaseManagerDialog : Form
{
    private readonly TextBox source = new() { Dock = DockStyle.Fill };
    private readonly TextBox assets = new() { Dock = DockStyle.Fill };
    private readonly TextBox output = new() { Dock = DockStyle.Fill };
    private readonly TextBox key = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown sequence = new() { Minimum = 1, Maximum = 1000000000, Value = 1, Dock = DockStyle.Fill };
    private readonly ComboBox role = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly ComboBox rid = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly Button create = new() { Text = "서명된 릴리스 생성", AutoSize = true };
    private readonly Button reissue = new() { Text = "릴리스 재발행", AutoSize = true };
    private readonly Button verifyClient = new() { Text = "런처 패키지 검사", AutoSize = true };
    private readonly Button verifyServer = new() { Text = "서버 패키지 검사", AutoSize = true };
    private readonly Button stop = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly TextBox log = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both };
    private readonly string repository;
    private CancellationTokenSource? running;
    private bool closeRequested;
    private string? lastReissueOutput;

    internal PatchReleaseManagerDialog(string root)
    {
        repository = Path.GetFullPath(root);
        Text = "패치 릴리스 및 패키지 검증";
        Width = 980; Height = 650;
        source.Text = Path.Combine(repository, "GameServer", "GameData");
        assets.Text = Path.Combine(repository, "GameViewer", "Assets");
        output.Text = Path.Combine(repository, "PatchRelease-Output");
        role.Items.AddRange(new object[] { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" }); role.SelectedIndex = 0;
        rid.Items.AddRange(new object[] { "win-x64", "linux-x64", "linux-arm64" }); rid.SelectedIndex = 0;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 2, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        void Add(string label, Control control, int index)
        {
            layout.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, index);
            layout.Controls.Add(control, 1, index);
        }
        Add("공개 데이터 원본", source, 0);
        Add("에셋 폴더", assets, 1);
        Add("출력/검사 폴더", OutputFolderButton.WithPath(output, extra: OutputFolderButton.Create(() => lastReissueOutput, "재발행 폴더 열기")), 2);
        Add("서명 개인키 경로", key, 3);
        Add("릴리스 시퀀스", sequence, 4);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true };
        actions.Controls.AddRange(new Control[] { create, reissue, verifyClient, verifyServer, role, rid, stop });
        layout.Controls.Add(actions, 1, 5);
        layout.Controls.Add(log, 0, 6); layout.SetColumnSpan(log, 2);
        Controls.Add(layout);
        create.Click += async (_, _) => await RunAsync("create_patch_release.py", new[] { "--source", source.Text, "--assets", assets.Text, "--output", output.Text, "--key", key.Text, "--sequence", sequence.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        reissue.Click += async (_, _) => await ReissueAsync();
        verifyClient.Click += async (_, _) => await RunAsync("Verify-LauncherPackage.py", new[] { output.Text });
        verifyServer.Click += async (_, _) => await RunAsync("Verify-ServerPackage.py", new[] { "--root", output.Text, "--role", role.Text, "--rid", rid.Text });
        stop.Click += (_, _) => running?.Cancel();
        FormClosing += (_, e) => { if (running != null) { closeRequested = true; e.Cancel = true; running.Cancel(); } };
        StudioTheme.Apply(this);
    }


    private async Task ReissueAsync()
    {
        if (running != null) return;
        using var dialog = new Form { Text = "서명 릴리스 재발행", Width = 780, Height = 410,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var fields = new (string Label, string Default)[]
        {
            ("보관 릴리스 저장소", ""), ("보관 릴리스 ID (SHA-256)", ""),
            ("현재 릴리스 저장소", ""), ("현재 릴리스 ID (SHA-256)", ""),
            ("새 출력 폴더 (미존재)", ""), ("서명 공개키 경로", ""),
            ("서명 개인키 경로", key.Text), ("새 시퀀스", sequence.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = fields.Length + 1, Padding = new Padding(8) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 185));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var inputs = new TextBox[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            panel.Controls.Add(new Label { Text = fields[i].Label, Dock = DockStyle.Fill,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, i);
            inputs[i] = new TextBox { Text = fields[i].Default, Dock = DockStyle.Fill };
            panel.Controls.Add(i == 4 ? OutputFolderButton.WithPath(inputs[i]) : inputs[i], 1, i);
        }
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = "재발행 실행", DialogResult = DialogResult.OK, AutoSize = true };
        var cancelButton = new Button { Text = "취소", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(ok); buttons.Controls.Add(cancelButton);
        panel.Controls.Add(buttons, 1, fields.Length);
        dialog.Controls.Add(panel); dialog.AcceptButton = ok; dialog.CancelButton = cancelButton;
        StudioTheme.Apply(dialog);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var values = Array.ConvertAll(inputs, x => x.Text.Trim());
        if (Array.Exists(values, string.IsNullOrWhiteSpace) ||
            values[1].Length != 64 || values[3].Length != 64 ||
            !IsHex(values[1]) || !IsHex(values[3]) ||
            !long.TryParse(values[7], out long number) || number < 1 ||
            !Directory.Exists(values[0]) || !Directory.Exists(values[2]) ||
            !File.Exists(values[5]) || !File.Exists(values[6]) ||
            Directory.Exists(values[4]) || File.Exists(values[4]) ||
            !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(values[4]))))
        {
            MessageBox.Show(this, "입력 경로, 공개/개인키, 64자리 릴리스 ID, 시퀀스 또는 미존재 출력 폴더를 확인하세요.");
            return;
        }
        lastReissueOutput = Path.GetFullPath(values[4]);
        await RunAsync("Reissue-PatchRelease.py", new[] {
            "--archive", values[0], "--release", values[1],
            "--current-store", values[2], "--current-release", values[3],
            "--output", values[4], "--public", values[5],
            "--private", values[6], "--sequence", values[7]
        });
    }

    private static bool IsHex(string value)
    {
        foreach (char c in value)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        return true;
    }

    private async Task RunAsync(string script, string[] args)
    {
        if (running != null) return;
        string path = Path.Combine(repository, "GameTool", "Scripts", "Deployment", "Patch", script);
        if (!File.Exists(path)) { MessageBox.Show(this, "스크립트를 찾지 못했습니다: " + path); return; }
        if (script == "create_patch_release.py" && (!File.Exists(key.Text) || Directory.Exists(output.Text) || File.Exists(output.Text)))
        { MessageBox.Show(this, "서명 개인키가 존재하고 출력 경로는 아직 존재하지 않아야 합니다."); return; }
        running = new CancellationTokenSource();
        create.Enabled = reissue.Enabled = verifyClient.Enabled = verifyServer.Enabled = false; stop.Enabled = true;
        log.Clear();
        try
        {
            var command = new string[args.Length + 1]; command[0] = path; Array.Copy(args, 0, command, 1, args.Length);
            var result = await ToolExecutionService.RunAsync("python", command, repository, running.Token);
            log.AppendText(result.StandardOutput + Environment.NewLine);
            if (!string.IsNullOrWhiteSpace(result.StandardError)) log.AppendText(result.StandardError + Environment.NewLine);
            log.AppendText("종료 코드: " + result.ExitCode + Environment.NewLine);
        }
        catch (OperationCanceledException) { log.AppendText("작업 취소됨" + Environment.NewLine); }
        catch (Exception ex) { log.AppendText("오류: " + ex.Message + Environment.NewLine); }
        finally
        {
            running.Dispose(); running = null;
            create.Enabled = reissue.Enabled = verifyClient.Enabled = verifyServer.Enabled = true; stop.Enabled = false;
            if (closeRequested && !IsDisposed) Close();
        }
    }
}
