using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT54B: explicit binary-only server publish and read-only package structure verification.</summary>
internal sealed class ServerPackageManagerDialog : Form
{
    private readonly string root;
    private readonly ComboBox role = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly ComboBox runtime = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly CheckBox selfContained = new() { Text = "Self-contained", AutoSize = true };
    private readonly TextBox destination = new() { Width = 470, PlaceholderText = "출력 폴더 또는 검사할 패키지 폴더" };
    private readonly Button publish = new() { Text = "새 패키지 생성", AutoSize = true };
    private readonly Button verify = new() { Text = "기존 패키지 검증", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private CancellationTokenSource? running;
    private bool closeRequested;
    internal bool IsWorkRunning => running != null;
    internal void RequestCancel() => running?.Cancel();

    internal ServerPackageManagerDialog(string repositoryRoot)
    {
        root = Path.GetFullPath(repositoryRoot);
        Text = "서버 패키지 생성 및 구조 검증";
        Width = 1050; Height = 620; MinimumSize = new Size(760, 450);
        StartPosition = FormStartPosition.CenterParent;
        role.Items.AddRange(new object[] { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" }); role.SelectedIndex = 0;
        runtime.Items.AddRange(new object[] { "win-x64", "linux-x64", "linux-arm64" }); runtime.SelectedIndex = 0;
        var controls = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 132, AutoScroll = true, Padding = new Padding(8), WrapContents = true };
        controls.Controls.AddRange(new Control[] { role, runtime, selfContained, OutputFolderButton.WithPath(destination, fill: false), publish, verify, cancel });
        var warning = new Label { Dock = DockStyle.Top, Height = 55, Padding = new Padding(10, 5, 10, 0), Text = "생성: 출력 폴더가 없어야 하며 상위 폴더는 존재해야 합니다. 검사: 기존 폴더를 읽기 전용으로 검사합니다.\n패키지 구조 검사는 비밀정보 전체 스캔이나 서버 정상 동작을 보증하지 않습니다." };
        Controls.Add(log); Controls.Add(warning); Controls.Add(controls);
        publish.Click += async (_, _) => await ExecuteAsync(false);
        verify.Click += async (_, _) => await ExecuteAsync(true);
        cancel.Click += (_, _) => running?.Cancel();
        FormClosing += (_, e) => { if (running != null) { closeRequested = true; e.Cancel = true; running.Cancel(); } };
        StudioTheme.Apply(this);
    }

    private async Task ExecuteAsync(bool verifyOnly)
    {
        if (running != null) return;
        string path;
        try { path = Path.GetFullPath(destination.Text.Trim()); }
        catch { MessageBox.Show(this, "유효한 절대 경로를 입력하세요."); return; }
        if (string.IsNullOrWhiteSpace(destination.Text)) { MessageBox.Show(this, "출력 또는 검사 폴더를 입력하세요."); return; }
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        { MessageBox.Show(this, "프로젝트 내부 폴더를 배포 대상으로 사용할 수 없습니다."); return; }
        if (verifyOnly ? !Directory.Exists(path) : Directory.Exists(path) || File.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
        { MessageBox.Show(this, verifyOnly ? "검사할 패키지 폴더가 없습니다." : "출력 폴더는 존재하지 않아야 하며 상위 폴더가 있어야 합니다."); return; }
        string roleName = role.SelectedItem!.ToString()!;
        string rid = runtime.SelectedItem!.ToString()!;
        string script = Path.Combine(root, "GameTool", "Scripts", "Server", "Deployment", "Publish-GameServer.ps1");
        string verifier = Path.Combine(root, "GameTool", "Scripts", "Client", "Deployment", "Patch", "Verify-ServerPackage.py");
        if (!File.Exists(verifyOnly ? verifier : script)) { MessageBox.Show(this, "배포 또는 검증 스크립트가 없습니다."); return; }
        if (!verifyOnly)
        {
            var preflight = OperationPreflight.Publish(root, path, new[] { OperationPreflight.ServerProject(root, roleName) }, script, python: true);
            preflight.ServerInputs();
            if (!OperationPreflightDialog.Confirm(this, "서버 패키지", $"{roleName} ({rid}) / Release\n{path}", preflight)) return;
        }
        running = new CancellationTokenSource(); publish.Enabled = verify.Enabled = false; cancel.Enabled = true; log.Clear();
        try
        {
            string exe = verifyOnly ? "python" : "powershell.exe";
            var args = verifyOnly
                ? new List<string> { verifier, "--root", path, "--role", roleName, "--rid", rid }
                : new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-RepositoryRoot", root, "-Role", roleName, "-Output", path, "-Runtime", rid };
            if (!verifyOnly && selfContained.Checked) args.Add("-SelfContained");
            var result = await ToolExecutionService.RunAsync(exe, args, root, running.Token);
            log.AppendText(result.StandardOutput + Environment.NewLine);
            if (!string.IsNullOrWhiteSpace(result.StandardError)) log.AppendText(result.StandardError + Environment.NewLine);
            log.AppendText($"종료 코드: {result.ExitCode}\r\n");
            if (result.ExitCode == 0)
            {
                log.AppendText(verifyOnly ? "패키지 구조 검사 통과\r\n" : "패키지 생성 및 구조 검사 완료\r\n");
                if (!verifyOnly)
                {
                    log.AppendText("버전 SHA-256 기준 기록 중…\r\n");
                    log.AppendText(await ReleaseVersionStore.RecordSuccessAsync(root, path, roleName + " / " + rid, "서버 패키지", running.Token) + Environment.NewLine);
                }
            }
            else log.AppendText("실패: 패키지를 배포하지 마세요.\r\n");
        }
        catch (OperationCanceledException) { log.AppendText("취소됨. 임시 출력 폴더가 남아 있는지 확인하세요.\r\n"); }
        catch (Exception ex) { log.AppendText("실행 실패: " + ex.Message + Environment.NewLine); }
        finally
        {
            running.Dispose(); running = null;
            if (closeRequested)
            {
                BeginInvoke(new Action(Close));
            }
            else
            {
                publish.Enabled = verify.Enabled = true; cancel.Enabled = false;
            }
        }
    }
}
