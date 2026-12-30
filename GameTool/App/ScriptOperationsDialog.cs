using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Safe entry points for migrated repository maintenance and multi-server publishing.</summary>
internal sealed class ScriptOperationsDialog : Form
{
    private readonly string root;
    private readonly bool publish;
    private readonly ComboBox operation = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox output = new() { Dock = DockStyle.Top, PlaceholderText = "새 배포 폴더의 전체 경로" };
    private readonly TextBox log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Button run = new() { Text = "실행", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private CancellationTokenSource? cancellation;
    private readonly BatchedExecutionOutput outputBuffer;
    internal bool IsWorkRunning => cancellation != null;
    internal void RequestCancel() => cancellation?.Cancel();

    internal ScriptOperationsDialog(string repositoryRoot, bool publishMode)
    {
        root = repositoryRoot;
        outputBuffer = new BatchedExecutionOutput(log);
        publish = publishMode;
        Text = publish ? "전체 서버 배포" : "맵·리소스 정리 검사";
        Size = new Size(860, 560);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(620, 400);
        if (publish)
        {
            operation.Items.Add("전체 서버 Release 배포 (win-x64)");
        }
        else
        {
            operation.Items.Add("맵 정리 대상 검사 (삭제하지 않음)");
            operation.Items.Add("클라이언트 빌드 캐시 검사 (삭제하지 않음)");
            operation.Items.Add("경관 이미지 참조 상세 검사");
            operation.Items.Add("타일 사용량 검사");
            operation.Items.Add("미참조 경관 후보 검사");
            operation.Items.Add("구형 경관 카탈로그 검사");
        }
        operation.SelectedIndex = 0;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.Add(cancel);
        actions.Controls.Add(run);
        var header = new Panel { Dock = DockStyle.Top, Height = publish ? 118 : 80, Padding = new Padding(12) };
        var hint = new Label { Dock = DockStyle.Top, Height = 32, Text = publish
            ? "기존 폴더는 덮어쓰지 않습니다. 새 출력 경로를 입력하세요."
            : "검사만 실행합니다. 파일 삭제는 수행하지 않습니다." };
        if (publish)
        {
            var outputRow = OutputFolderButton.WithPath(output);
            outputRow.Dock = DockStyle.Top;
            header.Controls.Add(outputRow);
        }
        header.Controls.Add(operation);
        header.Controls.Add(hint);
        Controls.Add(log);
        Controls.Add(actions);
        Controls.Add(header);
        run.Click += async (_, _) => await ExecuteAsync();
        cancel.Click += (_, _) => cancellation?.Cancel();
        FormClosing += (_, e) => { if (cancellation != null) { e.Cancel = true; cancellation.Cancel(); } };
    }

    private async Task ExecuteAsync()
    {
        if (cancellation != null) return;
        bool pythonAudit = !publish && operation.SelectedIndex >= 1;
        string relative = publish ? "Server/Deployment/Publish-AllGameServers.ps1" : operation.SelectedIndex switch
        {
            0 => "Client/Map/Remove-LegacyMapAssets.ps1",
            1 => "Client/Build/Clear-ClientBuildCache.py",
            2 => "Client/Assets/Audit/Audit-AssetReferences.py",
            3 => "Client/Assets/Audit/Audit-TileAssets.py",
            4 => "Client/Assets/Audit/Audit-UnusedLandscape.py",
            5 => "Client/Assets/Audit/Audit-LegacyCatalogs.py",
            _ => throw new InvalidOperationException("Unknown audit")
        };
        string script = Path.Combine(root, "GameTool", "Scripts", relative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(script)) { MessageBox.Show(this, "스크립트를 찾을 수 없습니다: " + script); return; }
        var args = pythonAudit
            ? new List<string> { script, "--root", root }
            : new List<string> { "-NoProfile", "-NonInteractive", "-File", script };
        string? publishOutput = null;
        if (publish)
        {
            if (string.IsNullOrWhiteSpace(output.Text)) { MessageBox.Show(this, "출력 경로를 입력하세요."); return; }
            string target;
            try { target = Path.GetFullPath(output.Text.Trim()); }
            catch (Exception ex) { MessageBox.Show(this, "출력 경로 오류: " + ex.Message); return; }
            if (string.IsNullOrWhiteSpace(output.Text) || !Directory.Exists(Path.GetDirectoryName(target)) || Directory.Exists(target) || File.Exists(target))
            { MessageBox.Show(this, "존재하는 상위 폴더 아래의 새로운 출력 폴더 경로를 지정하세요."); return; }
            var preflight = OperationPreflight.Publish(root, target,
                new[] { "AccountServer", "GatewayServer", "ZoneServer", "PatchServer" }.Select(role => OperationPreflight.ServerProject(root, role)),
                script, python: true);
            preflight.ServerInputs();
            preflight.RequireFile(Path.Combine(root, "GameTool", "Scripts", "Server", "Deployment", "Publish-GameServer.ps1"), "개별 서버 게시 스크립트");
            preflight.JsonConfig("GameServer/Config/gatewayserver_account_config.json", "syntax");
            preflight.JsonConfig("GameServer/Config/zoneserver_config.json", "syntax");
            preflight.Warn("서버 Config", "공통 Config는 비밀 정보를 포함할 수 있습니다. 배포 전 공개 범위와 접근 권한을 확인하세요.");
            if (!OperationPreflightDialog.Confirm(this, "전체 서버 배포", "Release / win-x64\n" + target, preflight)) return;
            publishOutput = target;
            args.AddRange(new[] { "-Output", target, "-Runtime", "win-x64" });
        }
        else if (operation.SelectedIndex == 0) args.AddRange(new[] { "-Root", root });
        cancellation = new CancellationTokenSource();
        run.Enabled = false;
        cancel.Enabled = true;
        outputBuffer.Reset(); log.Clear();
        try
        {
            int exit = await ToolProcessRunner.RunAsync(pythonAudit ? "python" : "powershell.exe", args, root,
                outputBuffer.Enqueue, cancellation.Token);
            await outputBuffer.FlushRemainingAsync();
            log.AppendText($"완료: 종료 코드 {exit}{Environment.NewLine}");
            if (exit == 0 && publishOutput != null)
            {
                log.AppendText("버전 SHA-256 기준 기록 중…" + Environment.NewLine);
                log.AppendText(await ReleaseVersionStore.RecordSuccessAsync(root, publishOutput, "전체 서버 / win-x64", "전체 서버 배포", cancellation.Token) + Environment.NewLine);
            }
        }
        catch (OperationCanceledException) { outputBuffer.Enqueue("작업 취소됨"); }
        catch (Exception ex) { outputBuffer.Enqueue("오류: " + ex.Message); }
        finally { if (!IsDisposed && !Disposing) await outputBuffer.FlushRemainingAsync(); cancellation.Dispose(); cancellation = null; if (!IsDisposed && !Disposing) { run.Enabled = true; cancel.Enabled = false; } }
    }
}
