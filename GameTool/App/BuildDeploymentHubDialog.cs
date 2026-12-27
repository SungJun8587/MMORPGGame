using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>
/// Navigation-only hub: each existing workflow remains responsible for its
/// own validation, user confirmations and execution.
/// </summary>
internal sealed class BuildDeploymentHubDialog : Form
{
    private readonly string repositoryRoot;
    private readonly string gameDataRoot;

    internal BuildDeploymentHubDialog(string repositoryRoot, string gameDataRoot)
    {
        this.repositoryRoot = repositoryRoot;
        this.gameDataRoot = gameDataRoot;
        Text = "배포·패키지 센터";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(720, 480);
        Size = new Size(880, 600);
        AutoScaleMode = AutoScaleMode.Dpi;

        var heading = new Label
        {
            Dock = DockStyle.Top,
            Height = 62,
            Padding = new Padding(16, 12, 12, 5),
            Text = "배포·패키지 센터\n배포 및 패키징 작업을 선택합니다. 작업은 자동 실행되지 않습니다.",
            Font = new Font((SystemFonts.MessageBoxFont ?? Control.DefaultFont).FontFamily, 10, FontStyle.Bold)
        };
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(12, 6) };
        var deploy = new TabPage("패키지·배포") { AutoScroll = true };
        tabs.TabPages.Add(deploy);
        AddTasks(deploy, new (string title, string description, Func<Form> open)[]
        {
            ("정식 릴리스 배포 관리", "공식 릴리스 배포 절차", () => new OfficialPublishDialog()),
            ("클라이언트 런처 패키지 배포", "GameViewer 런처 배포", () => new LauncherPublishDialog(repositoryRoot)),
            ("Release 패키지 생성·검증", "패키지 생성 및 무결성 검사", () => new DeploymentPackageDialog(gameDataRoot)),
            ("패치 파일 내보내기", "클라이언트 패치 파일 생성", () => new PatchExportDialog()),
            ("서버 배포 스크립트 실행", "서버 배포 자동화 스크립트", () => new ScriptOperationsDialog(repositoryRoot, true))
        });
        var note = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 34,
            Padding = new Padding(16, 6, 8, 4),
            Text = "서버 배포는 별도 도구에서 명시적으로 실행합니다. 기존 확인 절차는 유지됩니다.",
            AutoEllipsis = true
        };
        Controls.Add(tabs);
        Controls.Add(note);
        Controls.Add(heading);
    }

    private void AddTasks(TabPage page, (string title, string description, Func<Form> open)[] tasks)
    {
        var list = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = tasks.Length,
            Padding = new Padding(12)
        };
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < tasks.Length; i++)
        {
            var task = tasks[i];
            list.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            var button = new Button
            {
                Dock = DockStyle.Fill,
                Height = 66,
                Margin = new Padding(4, 3, 4, 3),
                Text = task.title + Environment.NewLine + task.description,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                AccessibleDescription = task.description,
                UseVisualStyleBackColor = true
            };
            button.Click += (_, _) => OpenDialog(task.open);
            list.Controls.Add(button, 0, i);
        }
        page.Controls.Add(list);
        page.Resize += (_, _) => list.Width = Math.Max(200, page.ClientSize.Width - 24);
        list.Width = Math.Max(200, page.ClientSize.Width - 24);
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
            MessageBox.Show(this, ex.Message, "빌드·배포 도구 실행 오류",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
