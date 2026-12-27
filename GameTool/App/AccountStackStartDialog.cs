using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class AccountStackStartDialog : Form
{
    private readonly string root;
    private readonly NumericUpDown zone = new() { Minimum = 1, Maximum = 10, Value = 1, Width = 64 };
    private readonly ComboBox configuration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };

    internal AccountStackStartDialog(string repositoryRoot)
    {
        root = repositoryRoot;
        Text = "계정 서버 스택 시작";
        Size = new Size(760, 380);
        MinimumSize = new Size(580, 300);
        StartPosition = FormStartPosition.CenterParent;
        configuration.Items.AddRange(new object[] { "Release", "Debug" });
        configuration.SelectedIndex = 0;
        var launch = new Button { Text = "별도 콘솔에서 시작", AutoSize = true };
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, Padding = new Padding(8), WrapContents = false };
        top.Controls.Add(new Label { Text = "Zone", AutoSize = true, Margin = new Padding(8, 8, 4, 0) });
        top.Controls.Add(zone);
        top.Controls.Add(configuration);
        top.Controls.Add(launch);
        Controls.Add(output);
        Controls.Add(top);
        output.Text = "서버 모니터링과 종료 확인을 위해 PowerShell 콘솔을 별도로 엽니다.\r\n" +
                      "서버 실행 중에는 콘솔을 유지하세요. 종료는 기존 서버 관리 메뉴에서 수행할 수 있습니다.\r\n" +
                      "개발용 HTTPS 인증서는 사전에 설정해야 합니다.";
        launch.Click += (_, _) => Launch();
    }

    private void Launch()
    {
        string script = Path.Combine(root, "GameTool", "Scripts", "Server", "Process", "Start-AccountStack.ps1");
        if (!File.Exists(script)) { MessageBox.Show(this, "스크립트를 찾을 수 없습니다: " + script); return; }
        if (!Directory.Exists(Path.Combine(root, "GameServer"))) { MessageBox.Show(this, "GameServer 폴더가 없습니다."); return; }
        if (MessageBox.Show(this, $"Zone {zone.Value} 및 계정 서버 스택을 {configuration.Text}로 시작하시겠습니까?", "서버 시작", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try
        {
            // Start a visible, independent console: this script monitors child servers until shutdown.
            // -NoExit keeps errors visible; -File arguments are fixed and validated by the UI.
            string args = $"-NoProfile -NoExit -ExecutionPolicy Bypass -File \"{script}\" -Zones {zone.Value} -Configuration {configuration.Text}";
            Process.Start(new ProcessStartInfo("powershell.exe", args) { WorkingDirectory = root, UseShellExecute = true });
            output.AppendText($"\r\n시작 요청: Zone {zone.Value}, {configuration.Text} (별도 콘솔)\r\n");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "서버 시작 오류", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
