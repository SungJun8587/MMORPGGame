using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class LocalProcessStopDialog : Form
{
    private readonly string root;
    private readonly ComboBox mode = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Button run = new() { Text = "선택한 프로세스 종료", AutoSize = true };
    private readonly Button cancel = new() { Text = "작업 취소", AutoSize = true, Enabled = false };
    private CancellationTokenSource? cancellation;

    internal LocalProcessStopDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "로컬 게임 프로세스 종료";
        Size = new Size(820, 500);
        MinimumSize = new Size(600, 360);
        StartPosition = FormStartPosition.CenterParent;
        mode.Items.Add("서버만 종료 (Account / Gateway / Zone)");
        mode.Items.Add("서버 및 GameViewer 종료");
        mode.SelectedIndex = 0;
        var header = new Panel { Dock = DockStyle.Top, Height = 92, Padding = new Padding(12) };
        header.Controls.Add(mode);
        header.Controls.Add(new Label { Dock = DockStyle.Top, Height = 36, Text = "저장소 내부 실행 파일만 종료합니다. 강제 종료 시 미저장 데이터가 손실될 수 있습니다." });
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(cancel);
        footer.Controls.Add(run);
        Controls.Add(log);
        Controls.Add(footer);
        Controls.Add(header);
        run.Click += async (_, _) => await StopAsync();
        cancel.Click += (_, _) => cancellation?.Cancel();
        FormClosing += (_, _) => cancellation?.Cancel();
    }

    private async Task StopAsync()
    {
        if (cancellation != null) return;
        var script = Path.Combine(root, "GameTool", "Scripts", "Server", "Process", "Stop-LocalGameProcesses.ps1");
        if (!File.Exists(script)) { MessageBox.Show(this, "스크립트가 없습니다: " + script); return; }
        string selected = mode.SelectedIndex == 0 ? "Server" : "All";
        string message = selected == "All" ? "서버와 GameViewer를 강제로 종료하시겠습니까?" : "Account/Gateway/Zone 서버를 강제로 종료하시겠습니까?";
        if (MessageBox.Show(this, message + Environment.NewLine + "미저장 데이터가 손실될 수 있습니다.", "프로세스 종료 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        cancellation = new CancellationTokenSource();
        run.Enabled = false;
        cancel.Enabled = true;
        log.Clear();
        try
        {
            var args = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Mode", selected, "-Confirmed" };
            int exit = await ToolProcessRunner.RunAsync("powershell.exe", args, root,
                line => { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => log.AppendText(line + Environment.NewLine))); }, cancellation.Token);
            if (!IsDisposed) log.AppendText("종료 코드: " + exit + Environment.NewLine);
        }
        catch (OperationCanceledException) { if (!IsDisposed) log.AppendText("작업 취소됨" + Environment.NewLine); }
        catch (Exception ex) { if (!IsDisposed) log.AppendText("오류: " + ex.Message + Environment.NewLine); }
        finally
        {
            cancellation.Dispose();
            cancellation = null;
            if (!IsDisposed) { run.Enabled = true; cancel.Enabled = false; }
        }
    }
}
