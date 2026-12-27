using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>
/// Single navigation point for existing server-management workflows.
/// Does not launch, stop or deploy servers without an explicit user action
/// in the original specialized dialog.
/// </summary>
internal sealed class ServerOperationsHubDialog : Form
{
    private readonly string repositoryRoot;
    private readonly string gameDataRoot;

    internal ServerOperationsHubDialog(string repositoryRoot, string gameDataRoot)
    {
        this.repositoryRoot = repositoryRoot;
        this.gameDataRoot = gameDataRoot;
        Text = "서버 관리 센터";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(660, 440);
        Size = new Size(820, 530);
        AutoScaleMode = AutoScaleMode.Dpi;

        var heading = new Label
        {
            Dock = DockStyle.Top,
            Height = 65,
            Padding = new Padding(18, 14, 12, 4),
            Text = "서버 관리 센터\n로컬·원격 서버 작업을 한곳에서 선택합니다.",
            Font = new Font((SystemFonts.MessageBoxFont ?? Control.DefaultFont).FontFamily, 11, FontStyle.Bold)
        };
        var tasks = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 12),
            ColumnCount = 2, RowCount = 2
        };
        tasks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        tasks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        tasks.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        tasks.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        AddTask(tasks, 0, 0, "로컬 서버 관리",
            "실행 상태·CPU·로그 확인과 소유 프로세스 제어",
            () => OpenDialog(() => new ServerManagerDialog(gameDataRoot)));
        AddTask(tasks, 1, 0, "원격 서버 관리 (ServerFleet)",
            "원격 서버 상태 확인, 배포 및 실행",
            () => OpenDialog(() => new ServerFleetDialog(repositoryRoot)));
        AddTask(tasks, 0, 1, "계정 서버 스택 시작",
            "계정·게이트웨이·존 서버 시작",
            () => OpenDialog(() => new AccountStackStartDialog(repositoryRoot)));
        AddTask(tasks, 1, 1, "로컬 프로세스 종료 (주의)",
            "강제 종료 등 위험 작업은 별도 확인 창에서 수행",
            () => OpenDialog(() => new LocalProcessStopDialog(repositoryRoot)));

        var note = new Label
        {
            Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(18, 5, 12, 5),
            Text = "이 화면은 실행 경로만 통합합니다. 기존 각 도구의 실행·종료 안전장치는 그대로 유지합니다.",
            AutoEllipsis = true
        };
        Controls.Add(tasks);
        Controls.Add(note);
        Controls.Add(heading);
    }

    private static void AddTask(TableLayoutPanel table, int col, int row,
        string title, string description, Action action)
    {
        var button = new Button
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(6),
            Text = title + Environment.NewLine + Environment.NewLine + description,
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true,
            UseVisualStyleBackColor = true,
            AccessibleDescription = description
        };
        button.Click += (_, _) => action();
        table.Controls.Add(button, col, row);
    }

    private void OpenDialog(Func<Form> factory)
    {
        try
        {
            using var dialog = factory();
            dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "서버 관리 도구 실행 오류",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
