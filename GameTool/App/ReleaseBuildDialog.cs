using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows.Forms;

namespace Game.Tool;
internal sealed class ReleaseBuildDialog : Form
{
    readonly TextBox root = new() { Dock = DockStyle.Fill };
    readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both };
    readonly Button start = new() { Text = "Release 빌드", AutoSize = true };
    readonly CheckBox toolOnly = new() { Text = "GameTool만 빌드", AutoSize = true, Checked = true };
    readonly Button browse = new() { Text = "프로젝트 선택", AutoSize = true };
    readonly Button cancel = new() { Text = "취소", Enabled = false };
    readonly string dataRoot;
    readonly ProgressBar progress = new() { Dock = DockStyle.Bottom, Height = 20 };
    CancellationTokenSource? running;
    string? lastLogFolder;
    static readonly string[] Projects = {
        "GameServer/AccountServer/Game.AccountServer.csproj",
        "GameServer/GatewayServer/Game.GatewayServer.csproj",
        "GameServer/ZoneServer/Game.ZoneServer.csproj",
        "GameViewer/App/GameViewer.App.csproj",
        "GameTool/GameTool.csproj"
    };
    public ReleaseBuildDialog(string data)
    {
        dataRoot = data;
        Text = "Release Build Manager — BUILD ONLY"; Width = 1000; Height = 700;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { browse, start, cancel, toolOnly, OutputFolderButton.Create(() => lastLogFolder, "빌드 로그 폴더 열기") });
        layout.Controls.Add(root, 0, 0); layout.Controls.Add(buttons, 0, 1); layout.Controls.Add(output, 0, 2);
        Controls.Add(layout); Controls.Add(progress); progress.BringToFront();
        if (Directory.Exists(data))
            for (DirectoryInfo? d = new DirectoryInfo(data); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, Projects[4]))) { root.Text = d.FullName; break; }
        browse.Click += (_, _) => { using var picker = new FolderBrowserDialog(); if (picker.ShowDialog(this) == DialogResult.OK) root.Text = picker.SelectedPath; };
        start.Click += async (_, _) => await BuildAsync();
        cancel.Click += (_, _) => running?.Cancel();
        FormClosing += (_, e) => { if (running != null) { e.Cancel = true; running.Cancel(); } };
        StudioTheme.Apply(this);
    }
    async Task BuildAsync()
    {
        if (running != null) return;
        if (string.IsNullOrWhiteSpace(root.Text)) { MessageBox.Show(this, "프로젝트 루트를 선택하세요."); return; }
        using var picker = new FolderBrowserDialog { Description = "빌드 로그 저장 폴더" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        using var cts = new CancellationTokenSource();
        var projects = toolOnly.Checked ? new[] { Projects[4] } : Projects;
        toolOnly.Enabled = false; browse.Enabled = false;
        running = cts; start.Enabled = false; cancel.Enabled = true; root.ReadOnly = true; output.Clear();
        string state = "Failed", error = "";
        bool auditPassed = false;
        int auditErrors = 0, auditWarnings = 0;
        progress.Value = 0; progress.Maximum = projects.Length + 2;
        var results = new List<object>();
        string? logDir = null;
        try
        {
            string projectRoot = Path.GetFullPath(root.Text);
            logDir = Path.Combine(picker.SelectedPath, "ReleaseBuild_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(logDir);
            lastLogFolder = logDir;
            foreach (string project in projects)
                if (!File.Exists(Path.Combine(projectRoot, project))) throw new FileNotFoundException(project);
            if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(Path.Combine(dataRoot, "Maps")))
                throw new IOException("Select valid GameData in ToolHome before building.");
            string auditRoot = Path.GetFullPath(dataRoot);
            output.AppendText("AUDIT: " + auditRoot + Environment.NewLine);
            var issues = await Task.Run(() => WorldAuditDialog.Audit(auditRoot), cts.Token);
            auditErrors = issues.Count(i => i.Level == "ERROR");
            auditWarnings = issues.Count(i => i.Level == "WARN");
            File.WriteAllText(Path.Combine(logDir, "world.audit.json"), JsonSerializer.Serialize(new { Root = auditRoot, CheckedUtc = DateTime.UtcNow, Passed = auditErrors == 0, Issues = issues }, new JsonSerializerOptions { WriteIndented = true }));
            cts.Token.ThrowIfCancellationRequested();
            output.AppendText($"AUDIT: {auditErrors} errors / {auditWarnings} warnings" + Environment.NewLine);
            foreach (var issue in issues.Where(i => i.Level == "ERROR" || i.Level == "WARN"))
                output.AppendText($"{issue.Level}: {issue.File}: {issue.Message}" + Environment.NewLine);
            if (auditErrors != 0) { state = "AuditBlocked"; throw new InvalidDataException("World audit failed; build blocked."); }
            auditPassed = true; progress.Value++;
            int sdk = await RunAsync(projectRoot, new[] { "--info" }, Path.Combine(logDir, "sdk.log"), cts.Token);
            if (sdk != 0) throw new InvalidOperationException("SDK check failed: " + sdk);
            progress.Value++;
            foreach (string project in projects)
            {
                cts.Token.ThrowIfCancellationRequested();
                string name = Path.GetFileNameWithoutExtension(project);
                output.AppendText("BUILD: " + name + Environment.NewLine);
                int exit = await RunAsync(projectRoot, new[] { "build", Path.Combine(projectRoot, project), "-c", "Release", "--nologo", "--no-incremental" }, Path.Combine(logDir, name + ".log"), cts.Token);
                results.Add(new { Project = project, ExitCode = exit });
                if (exit != 0) throw new InvalidOperationException("Build failed: " + name);
                progress.Value++;
            }
            cts.Token.ThrowIfCancellationRequested();
            state = "BuildPassed";
        }
        catch (OperationCanceledException) { state = "Cancelled"; }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            try
            {
                if (logDir != null && Directory.Exists(logDir))
                    File.WriteAllText(Path.Combine(logDir, "build.result.json"), JsonSerializer.Serialize(new { Status = state, Error = error, Projects = results, AuditPassed = auditPassed, AuditErrors = auditErrors, AuditWarnings = auditWarnings, DeploymentApproved = false, RuntimeVerified = false }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { output.AppendText("Report error: " + ex.Message + Environment.NewLine); }
            output.AppendText(state + " " + error + Environment.NewLine);
            running = null; toolOnly.Enabled = true; browse.Enabled = true; start.Enabled = true; cancel.Enabled = false; root.ReadOnly = false;
        }
    }
    async Task<int> RunAsync(string cwd, string[] args, string log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        using var writer = new StreamWriter(log);
        async Task Pump(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is string line)
            {
                writer.WriteLine(line); writer.Flush();
                output.AppendText(line + Environment.NewLine);
            }
        }
        if (!process.Start()) throw new InvalidOperationException("dotnet start failed");
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) {} catch (System.ComponentModel.Win32Exception) {} });
        await Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError), process.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        return process.ExitCode;
    }
}
