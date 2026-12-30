using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LauncherPublishDialog : Form
{
    private readonly string root;
    private readonly TextBox output = new() { Width = 520 };
    private readonly TextBox url = new() { Width = 520 };
    private readonly TextBox key = new() { Width = 520 };
    private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly TextBox log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private readonly Button run = new() { Text = "배포 시작", AutoSize = true };
    private readonly Button cancel = new() { Text = "작업 취소", AutoSize = true, Enabled = false };
    private Process? process;
    private System.Threading.CancellationTokenSource? versionCancellation;

    internal LauncherPublishDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "GameViewer 런처 패키지 배포";
        Size = new Size(820, 520);
        MinimumSize = new Size(660, 450);
        StartPosition = FormStartPosition.CenterParent;
        mode.Items.AddRange(new object[] { "Production", "Development" });
        mode.SelectedIndex = 0;
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 5, Height = 200, Padding = new Padding(12) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(int row, string name, Control control) { fields.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row); control.Anchor = AnchorStyles.Left | AnchorStyles.Right; fields.Controls.Add(control, 1, row); }
        Add(0, "출력 폴더 (신규)", OutputFolderButton.WithPath(output));
        Add(1, "패치 URL", url);
        Add(2, "공개키 PEM", key);
        Add(3, "배포 모드", mode);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.Add(run); buttons.Controls.Add(cancel);
        Add(4, "실행", buttons);
        Controls.Add(log); Controls.Add(fields);
        run.Click += async (_, _) => await PublishAsync();
        cancel.Click += (_, _) => { versionCancellation?.Cancel(); try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch (Exception ex) { Append(ex.Message); } };
        FormClosing += (_, e) => { if (!run.Enabled) { e.Cancel = true; MessageBox.Show(this, "배포 작업을 취소하거나 완료한 후 창을 닫으세요."); } };
        Append("출력 폴더는 존재하지 않아야 합니다. 비밀키가 아닌 공개키 PEM만 선택하세요.");
    }

    private void Append(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action<string>(Append), line); return; }
        log.AppendText(line + Environment.NewLine);
    }

    private async System.Threading.Tasks.Task PublishAsync()
    {
        string script = Path.Combine(root, "GameTool", "Scripts", "Client", "Deployment", "Publish-GameViewerLauncher.ps1");
        if (!File.Exists(script)) { MessageBox.Show(this, "배포 스크립트가 없습니다."); return; }
        string dest, pem;
        try { dest = Path.GetFullPath(output.Text.Trim()); pem = Path.GetFullPath(key.Text.Trim()); }
        catch { MessageBox.Show(this, "출력 폴더와 공개키 경로를 확인하세요."); return; }
        if (Directory.Exists(dest) || File.Exists(dest) || !Directory.Exists(Path.GetDirectoryName(dest)) || !File.Exists(pem)) { MessageBox.Show(this, "출력 폴더는 새 경로여야 하며, 상위 폴더와 공개키 파일은 존재해야 합니다."); return; }
        if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(mode.Text == "Development" && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) { MessageBox.Show(this, "패치 URL은 HTTPS여야 합니다. 개발 모드에서는 localhost HTTP도 허용됩니다."); return; }
        var preflight = OperationPreflight.Publish(root, dest, new[] { OperationPreflight.ViewerProject(root),
            Path.Combine(root, "GameViewer", "Launcher", "GameViewer.Launcher.csproj"),
            Path.Combine(root, "GameViewer", "Updater", "GameViewer.Updater.csproj") }, script, outside: false, python: true, pem: pem);
        preflight.ViewerInputs();
        preflight.RequireFile(Path.Combine(Path.GetDirectoryName(script)!, "Patch", "Verify-LauncherPackage.py"), "런처 패키지 검사 스크립트");
        preflight.RequireFile(Path.Combine(Path.GetDirectoryName(script)!, "Publish-GameViewer.ps1"), "클라이언트 게시 스크립트");
        preflight.RequireFile(Path.Combine(Path.GetDirectoryName(script)!, "Start-GameViewerLauncher.bat"), "런처 시작 배치");
        if (!OperationPreflightDialog.Confirm(this, "클라이언트 런처 배포", $"Release / {mode.Text}\n{dest}", preflight)) return;
        string versionTarget = "GameViewer Launcher / " + mode.Text;
        versionCancellation = new System.Threading.CancellationTokenSource();
        run.Enabled = false; cancel.Enabled = true;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Output", dest, "-PatchUrl", uri.AbsoluteUri, "-PublicKey", pem, "-Mode", mode.Text }) psi.ArgumentList.Add(arg);
            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process = p;
            p.OutputDataReceived += (_, e) => { if (e.Data != null) Append(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Append("ERROR: " + e.Data); };
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            await p.WaitForExitAsync();
            Append("종료 코드: " + p.ExitCode);
            if (p.ExitCode == 0)
            {
                Append("버전 SHA-256 기준 기록 중…");
                Append(await ReleaseVersionStore.RecordSuccessAsync(root, dest, versionTarget, "런처 배포", versionCancellation.Token));
            }
        }
        catch (Exception ex) { Append("실행 오류: " + ex.Message); }
        finally { process = null; versionCancellation?.Dispose(); versionCancellation = null; run.Enabled = true; cancel.Enabled = false; }
    }
}
