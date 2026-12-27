using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace GameTool.App;

internal sealed class ScriptAuditDialog : Form
{
    private readonly TextBox _output = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, WordWrap = false };
    private readonly Button _run = new() { Text = "스크립트 중복·참조 검사", Dock = DockStyle.Top, Height = 42 };
    private readonly string _root;
    private Process? _process;
    public ScriptAuditDialog(string root)
    {
        _root = root;
        Text = "스크립트 중복·참조 검사";
        Size = new Size(950, 620);
        Controls.Add(_output);
        Controls.Add(_run);
        _run.Click += async (_, _) => await RunAsync();
        FormClosing += (_, _) => { try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { } };
    }
    private async System.Threading.Tasks.Task RunAsync()
    {
        string script = Path.Combine(_root, "GameTool", "Scripts", "Tool", "Diagnostics", "Audit-GameToolScripts.py");
        if (!File.Exists(script)) { MessageBox.Show(this, "검사 스크립트를 찾을 수 없습니다: " + script); return; }
        _run.Enabled = false;
        _output.Clear();
        try
        {
            var psi = new ProcessStartInfo("python") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = _root, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("--root");
            psi.ArgumentList.Add(_root);
            using var process = new Process { StartInfo = psi };
            _process = process;
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            _output.Text = (await stdout) + Environment.NewLine + (await stderr) + Environment.NewLine + "Exit code: " + process.ExitCode;
        }
        catch (Exception ex) { _output.Text = ex.ToString(); }
        finally { _process = null; _run.Enabled = true; }
    }
}
