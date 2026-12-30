using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class ClientDataDeploymentDialog : Form
{
    private readonly TextBox source = new() { Dock = DockStyle.Fill };
    private readonly TextBox destination = new() { Dock = DockStyle.Fill };
    private readonly TextBox cache = new() { Dock = DockStyle.Fill };
    private readonly TextBox output = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Both, ReadOnly = true, WordWrap = false };
    private readonly Button export = new() { Text = "공개 데이터 내보내기", AutoSize = true };
    private readonly Button prepare = new() { Text = "캐시 생성", AutoSize = true };
    private readonly Button sync = new() { Text = "캐시 → 클라이언트 동기화", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", Enabled = false, AutoSize = true };
    private CancellationTokenSource? cancellation;
    private string? lastOutputFolder;

    public ClientDataDeploymentDialog(string serverData, string clientData)
    {
        Text = "클라이언트 공개 데이터 배포";
        Width = 950; Height = 610; MinimumSize = new Size(750, 440);
        StartPosition = FormStartPosition.CenterParent;
        source.Text = serverData;
        destination.Text = clientData;
        cache.Text = Path.Combine(Path.GetTempPath(), "MMORPGGame", "ClientDataCache");
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 3, Height = 116, Padding = new Padding(8) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(fields, 0, "서버 GameData", source);
        Add(fields, 1, "클라이언트 GameData", destination);
        Add(fields, 2, "캐시 폴더", cache);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(6) };
        bar.Controls.AddRange(new Control[] { export, prepare, sync, cancel, OutputFolderButton.Create(() => lastOutputFolder, "결과 폴더 열기") });
        var note = new Label { Dock = DockStyle.Top, Height = 48, Text = "서버 데이터를 직접 복사하지 않습니다. 공개 필드 정책을 적용한 결과만 배포합니다. 동기화 시 이전에 관리하던 JSON은 삭제될 수 있습니다.", Padding = new Padding(8) };
        Controls.Add(output); Controls.Add(note); Controls.Add(bar); Controls.Add(fields);
        export.Click += async (_, _) => await ExecuteAsync("export");
        prepare.Click += async (_, _) => await ExecuteAsync("cache");
        sync.Click += async (_, _) => await ExecuteAsync("sync");
        cancel.Click += (_, _) => cancellation?.Cancel();
        FormClosing += (_, _) => cancellation?.Cancel();
    }

    private static void Add(TableLayoutPanel panel, int row, string label, TextBox field)
    {
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        panel.Controls.Add(new Label { Text = label, Anchor = AnchorStyles.Left, AutoSize = true }, 0, row);
        panel.Controls.Add(row == 0 ? field : OutputFolderButton.WithPath(field), 1, row);
    }

    private void SetBusy(bool busy)
    {
        export.Enabled = prepare.Enabled = sync.Enabled = !busy;
        cancel.Enabled = busy;
    }

    private static string FindRepo(string path)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(path));
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameTool", "Scripts", "Data", "Export", "Export-ClientData.py")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("GameTool/Scripts/Client/Data/Export/Export-ClientData.py를 찾지 못했습니다.");
    }

    private async Task ExecuteAsync(string mode)
    {
        if (cancellation != null) return;
        string server, client, cachePath, repo;
        try
        {
            server = Path.GetFullPath(source.Text.Trim());
            client = Path.GetFullPath(destination.Text.Trim());
            cachePath = Path.GetFullPath(cache.Text.Trim());
            if (!Directory.Exists(server)) throw new DirectoryNotFoundException("서버 GameData 폴더가 없습니다.");
            if (string.Equals(server, client, StringComparison.OrdinalIgnoreCase) ||
                client.StartsWith(server + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                server.StartsWith(client + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("서버와 클라이언트 폴더는 서로 분리되어야 합니다.");
            repo = FindRepo(server);
            if (mode == "sync" && MessageBox.Show(this,
                "공개 데이터 캐시를 클라이언트로 동기화합니다. 이전에 이 도구가 관리한 JSON 파일은 제거될 수 있습니다. 계속하시겠습니까?",
                "GT52 동기화 확인", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "GT52 경로 확인"); return; }

        cancellation = new CancellationTokenSource();
        SetBusy(true);
        output.AppendText($"[{DateTime.Now:HH:mm:ss}] {mode} 시작{Environment.NewLine}");
        try
        {
            var data = Path.Combine(repo, "GameTool", "Scripts", "Data");
            string script;
            var args = new List<string>();
            if (mode == "export")
            {
                script = Path.Combine(data, "Export", "Export-ClientData.py");
                var exportPath = Path.Combine(cachePath, "exports", "export-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                args.AddRange(new[] { "--source", server, "--output", exportPath });
                lastOutputFolder = exportPath;
                output.AppendText("출력 폴더: " + exportPath + Environment.NewLine);
            }
            else
            {
                script = Path.Combine(data, "Cache", "Cache-ClientData.py");
                args.AddRange(new[] { "--source", server, "--cache", cachePath });
                lastOutputFolder = mode == "sync" ? client : cachePath;
                if (mode == "sync") args.AddRange(new[] { "--destination", client });
                else args.AddRange(new[] { "--pointer", Path.Combine(cachePath, "latest.txt") });
            }
            if (!File.Exists(script)) throw new FileNotFoundException("스크립트 파일 없음", script);
            args.Insert(0, script);
            var lines = new Queue<string>();
            int code = await ToolProcessRunner.RunAsync("python", args, repo,
                line => { lock (lines) { if (lines.Count >= 200) lines.Dequeue(); lines.Enqueue(line.Length > 4096 ? line[..4096] + " …" : line); } }, cancellation.Token);
            if (!IsDisposed && !Disposing)
            {
                foreach (var line in lines) BoundedExecutionOutput.Append(output, line);
                output.AppendText($"[{DateTime.Now:HH:mm:ss}] 종료 코드: {code}{Environment.NewLine}");
                if (code != 0) MessageBox.Show(this, "작업에 실패했습니다. 로그를 확인하세요.", "GT52", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) { if (!IsDisposed && !Disposing) output.AppendText("작업 취소됨" + Environment.NewLine); }
        catch (Exception ex) { if (!IsDisposed && !Disposing) output.AppendText("오류: " + ex.Message + Environment.NewLine); }
        finally
        {
            cancellation.Dispose(); cancellation = null;
            if (!IsDisposed && !Disposing) SetBusy(false);
        }
    }
}
