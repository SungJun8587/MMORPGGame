using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>GT54A: SQL inventory only. This dialog never authorizes or initiates failover.</summary>
internal sealed class GatewayFailoverAuditDialog : Form
{
    private readonly string root;
    private readonly TextBox defaultsFile = new() { Dock = DockStyle.Fill };
    private readonly TextBox database = new() { Dock = DockStyle.Fill, Text = "world" };
    private readonly TextBox mysql = new() { Dock = DockStyle.Fill, Text = "mysql" };
    private readonly TextBox result = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly Button run = new() { Text = "SQL 상태 조회 (읽기 전용)", AutoSize = true };
    private readonly Button cancel = new() { Text = "취소", AutoSize = true, Enabled = false };
    private CancellationTokenSource? running;
    private bool closeRequested;

    internal GatewayFailoverAuditDialog(string repository)
    {
        root = Path.GetFullPath(repository);
        Text = "Gateway 장애 복구 상태 진단";
        Width = 950; Height = 620; MinimumSize = new Size(700, 450);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 2, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        void Add(string title, Control control, int row)
        {
            layout.Controls.Add(new Label { Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            layout.Controls.Add(control, 1, row);
        }
        Add("MySQL defaults 파일", defaultsFile, 0);
        Add("데이터베이스", database, 1);
        Add("mysql 실행 파일", mysql, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true };
        actions.Controls.Add(run); actions.Controls.Add(cancel);
        actions.Controls.Add(new Label { Text = "조회 결과는 장애 전환 승인이 아닙니다. Redis/저널/외부 펜스 검증은 별도입니다.", AutoSize = true, Padding = new Padding(0, 9, 0, 0) });
        layout.Controls.Add(actions, 0, 3); layout.SetColumnSpan(actions, 2);
        layout.Controls.Add(result, 0, 4); layout.SetColumnSpan(result, 2);
        Controls.Add(layout);
        run.Click += async (_, _) => await RunAsync();
        cancel.Click += (_, _) => running?.Cancel();
        FormClosing += (_, e) => { if (running != null) { closeRequested = true; e.Cancel = true; running.Cancel(); } };
        StudioTheme.Apply(this);
    }

    private async Task RunAsync()
    {
        if (running != null) return;
        string script = Path.Combine(root, "GameTool", "Scripts", "Diagnostics", "Gateway", "inspect_gateway_failover_state.py");
        string defaults = defaultsFile.Text.Trim();
        string db = database.Text.Trim();
        string mysqlExe = mysql.Text.Trim();
        if (!File.Exists(script) || !File.Exists(defaults) || string.IsNullOrWhiteSpace(db) ||
            db.StartsWith("-", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(mysqlExe))
        {
            MessageBox.Show(this, "진단 스크립트, MySQL defaults 파일, DB 이름 및 mysql 실행 경로를 확인하세요.");
            return;
        }
        running = new CancellationTokenSource();
        run.Enabled = false; cancel.Enabled = true; result.Clear();
        try
        {
            // ArgumentList keeps paths and database names as individual arguments (no shell interpolation).
            var args = new List<string> { script, "--defaults-file", Path.GetFullPath(defaults), "--database", db, "--mysql", mysqlExe };
            var report = await ToolExecutionService.RunAsync("python", args, root, running.Token);
            result.AppendText(report.StandardOutput);
            if (!string.IsNullOrWhiteSpace(report.StandardError))
                result.AppendText(Environment.NewLine + "진단 오류가 발생했습니다. MySQL 연결 및 권한을 확인하세요." + Environment.NewLine);
            result.AppendText(Environment.NewLine + "종료 코드: " + report.ExitCode + Environment.NewLine);
            result.AppendText("참고: SQL 검사 결과가 정상이어도 자동 장애 전환은 승인되지 않습니다." + Environment.NewLine);
        }
        catch (OperationCanceledException) { result.AppendText("진단 취소됨" + Environment.NewLine); }
        catch (Exception ex) { result.AppendText("실행 실패: " + ex.GetType().Name + Environment.NewLine); }
        finally
        {
            running.Dispose(); running = null;
            if (closeRequested)
            {
                BeginInvoke(new Action(Close));
            }
            else
            {
                run.Enabled = true; cancel.Enabled = false;
            }
        }
    }
}
