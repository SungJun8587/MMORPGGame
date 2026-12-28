using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Explicit launcher for standalone diagnostic scripts; no automatic deployment or cleanup.</summary>
internal sealed class StandaloneScriptDiagnosticsDialog : Form
{
    private sealed record ScriptItem(string Title, string RelativePath, bool NeedsLog, string Description);
    private static readonly ScriptItem[] Items =
    {
        new("프레임 로그 분석 (PowerShell)", "Client/Diagnostics/Analyze-ClientFrameLog.ps1", true, "PACING / NETWORK / GPU 집계"),
        new("성능 로그 분석 (Python)", "Client/Diagnostics/Analyze-Performance.py", true, "프레임·지형·GPU·네트워크 분석"),
        new("서버 설정 테스트", "Server/Configuration/Test-ServerConfig.py", false, "서버 설정 검증 회귀 테스트"),
        new("서버 데이터 번들 테스트", "Server/Data/Test-ServerDataBundle.py", false, "스냅샷 및 변조 탐지 테스트"),
        new("서버 배포 테스트", "Server/Deployment/Test-ServerDeployment.py", false, "배포 모듈 테스트 (OpenSSL 필요 가능)"),
        new("서버 프로세스 테스트", "Server/Process/Test-GameServerProcess.py", false, "POSIX 전용 테스트는 Windows에서 건너뜀"),
        new("서버 스크립트 경로 검사", "Server/Test-ServerScriptLayout.py", false, "구 경로 참조 회귀 검사"),
        new("GameTool 스크립트 감사 테스트", "Tool/Diagnostics/Test-GameToolScriptsAudit.py", false, "스크립트 감사 도구 회귀 테스트")
    };

    private readonly string root;
    private readonly ListBox scripts = new() { Dock = DockStyle.Fill };
    private readonly TextBox logPath = new() { Dock = DockStyle.Fill, PlaceholderText = "프레임 로그 파일 경로 (분석 시 필요)" };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Button run = new() { Text = "선택 스크립트 실행", Width = 160 };
    private readonly Button cancel = new() { Text = "실행 취소", Width = 100, Enabled = false };
    private Process? active;

    internal StandaloneScriptDiagnosticsDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "독립 스크립트 진단·테스트";
        Size = new Size(950, 650);
        MinimumSize = new Size(700, 480);
        StartPosition = FormStartPosition.CenterParent;
        var left = new Panel { Dock = DockStyle.Left, Width = 340, Padding = new Padding(10) };
        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        var description = new Label { Dock = DockStyle.Top, Height = 55, Text = "스크립트를 선택한 후 실행하세요.\n테스트는 사용자가 명시적으로 실행할 때만 동작합니다." };
        foreach (var item in Items) scripts.Items.Add(item.Title);
        scripts.SelectedIndex = 0;
        scripts.SelectedIndexChanged += (_, _) => { if (scripts.SelectedIndex >= 0) logPath.Enabled = Items[scripts.SelectedIndex].NeedsLog; };
        var choose = new Button { Dock = DockStyle.Right, Width = 85, Text = "찾아보기" };
        choose.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "로그 파일|*.log|모든 파일|*.*" }; if (d.ShowDialog(this) == DialogResult.OK) logPath.Text = d.FileName; };
        var pathRow = new Panel { Dock = DockStyle.Top, Height = 34 };
        pathRow.Controls.Add(logPath); pathRow.Controls.Add(choose);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42 };
        actions.Controls.Add(run); actions.Controls.Add(cancel);
        run.Click += async (_, _) => await RunSelectedAsync();
        cancel.Click += (_, _) => { try { if (active is { HasExited: false }) active.Kill(entireProcessTree: true); } catch (Exception ex) { Append("취소 오류: " + ex.Message); } };
        left.Controls.Add(scripts); left.Controls.Add(description);
        right.Controls.Add(output); right.Controls.Add(actions); right.Controls.Add(pathRow);
        Controls.Add(right); Controls.Add(left);
        logPath.Enabled = true;
        FormClosing += (_, _) => { try { if (active is { HasExited: false }) active.Kill(entireProcessTree: true); } catch { /* process already exited */ } };
    }

    private void Append(string line)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired) { try { BeginInvoke(new Action<string>(Append), line); } catch (InvalidOperationException) { } return; }
        output.AppendText(line + Environment.NewLine);
    }

    private async Task RunSelectedAsync()
    {
        if (scripts.SelectedIndex < 0 || active != null) return;
        var item = Items[scripts.SelectedIndex];
        var script = Path.GetFullPath(Path.Combine(root, "GameTool", "Scripts", item.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(script)) { MessageBox.Show(this, "스크립트가 없습니다: " + script); return; }
        if (item.NeedsLog && !File.Exists(logPath.Text)) { MessageBox.Show(this, "분석할 로그 파일을 선택하세요."); return; }
        var python = script.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(python ? "python" : "powershell.exe")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (python) start.ArgumentList.Add(script);
        else { start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-File"); start.ArgumentList.Add(script); }
        if (item.NeedsLog) { if (python) start.ArgumentList.Add(logPath.Text); else { start.ArgumentList.Add("-Path"); start.ArgumentList.Add(logPath.Text); } }
        output.Clear(); Append("[실행] " + item.Title + " — " + item.Description);
        run.Enabled = false; cancel.Enabled = true;
        try
        {
            using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            active = process;
            process.OutputDataReceived += (_, e) => { if (e.Data != null) Append(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Append("[stderr] " + e.Data); };
            process.Start(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
            await process.WaitForExitAsync();
            Append("[종료 코드] " + process.ExitCode);
        }
        catch (Exception ex) { Append("[실행 실패] " + ex.Message); }
        finally { active = null; if (!IsDisposed) { run.Enabled = true; cancel.Enabled = false; } }
    }
}
