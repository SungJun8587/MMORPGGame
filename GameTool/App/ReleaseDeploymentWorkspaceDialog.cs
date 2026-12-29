using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Hosts the two existing release tools directly in a single tabbed workspace.</summary>
internal sealed class ReleaseDeploymentWorkspaceDialog : Form
{
    private readonly OfficialPublishDialog official;
    private readonly DeploymentPackageDialog package;
    private readonly TabControl tabs = new()
    {
        Dock = DockStyle.Fill, SizeMode = TabSizeMode.Fixed,
        ItemSize = new Size(218, 34), DrawMode = TabDrawMode.OwnerDrawFixed
    };

    internal ReleaseDeploymentWorkspaceDialog(string repositoryRoot)
    {
        Text = "정식 릴리스 관리";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1330, 820);
        MinimumSize = new Size(1020, 640);
        BackColor = Color.White;
        Font = new Font("맑은 고딕", 9F);

        official = new OfficialPublishDialog(repositoryRoot);
        package = new DeploymentPackageDialog(repositoryRoot);
        var heading = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.FromArgb(247, 249, 252) };
        heading.Controls.Add(new Label
        {
            Text = "Release 패키지 생성·검증 및 정식 Release 배포를 한 화면에서 관리합니다.",
            Dock = DockStyle.Bottom, Height = 23, ForeColor = Color.FromArgb(104, 116, 132),
            Padding = new Padding(18, 0, 0, 0), AutoEllipsis = true
        });
        heading.Controls.Add(new Label
        {
            Text = Text, Dock = DockStyle.Top, Height = 40, ForeColor = Color.FromArgb(34, 49, 68),
            Font = new Font("맑은 고딕", 14F, FontStyle.Bold), Padding = new Padding(17, 8, 0, 0)
        });

        tabs.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= tabs.TabPages.Count) return;
            bool selected = e.Index == tabs.SelectedIndex;
            var rect = tabs.GetTabRect(e.Index);
            using var bg = new SolidBrush(selected ? Color.White : Color.FromArgb(241, 244, 248));
            e.Graphics.FillRectangle(bg, rect);
            if (selected)
            {
                using var accent = new SolidBrush(Color.FromArgb(39, 111, 192));
                e.Graphics.FillRectangle(accent, rect.Left + 3, rect.Bottom - 4, rect.Width - 6, 4);
            }
            using var font = new Font("맑은 고딕", 7F, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, font, rect,
                selected ? Color.FromArgb(28, 92, 166) : Color.FromArgb(75, 88, 104),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };

        Controls.Add(tabs);
        Controls.Add(heading);
        Host("Release 패키지 생성검증", package);
        Host("정식 Release 배포", official);
        tabs.SelectedIndex = 0;
        tabs.SelectedIndexChanged += (_, _) => ActivateSelectedView();
        Shown += (_, _) => ActivateSelectedView();
        FormClosing += OnWorkspaceClosing;
    }

    private void Host(string title, Form view)
    {
        var page = new TabPage(title) { BackColor = Color.White, Padding = Padding.Empty };
        tabs.TabPages.Add(page);
        view.TopLevel = false;
        view.FormBorderStyle = FormBorderStyle.None;
        view.StartPosition = FormStartPosition.Manual;
        view.Dock = DockStyle.Fill;
        page.Controls.Add(view);
        // Keep both views alive, so switching tabs preserves inputs and logs.
        view.Show();
    }

    private void ActivateSelectedView()
    {
        if (tabs.SelectedTab == null || tabs.SelectedTab.Controls.Count == 0) return;
        if (tabs.SelectedTab.Controls[0] is Form view && !view.IsDisposed)
        {
            if (!view.Visible) view.Show();
            view.BringToFront();
        }
    }

    private void OnWorkspaceClosing(object? sender, FormClosingEventArgs e)
    {
        // Do not partially close a tab or dispose controls while either async job
        // is still publishing. Cancellation remains handled by the original tools.
        if (official.IsWorkRunning || package.IsWorkRunning)
        {
            e.Cancel = true;
            official.RequestCancel();
            package.RequestCancel();
            MessageBox.Show(this, "진행 중인 작업에 취소를 요청했습니다. 작업 종료 후 창을 다시 닫아 주세요.",
                "정식 릴리스 관리", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!official.IsDisposed) official.Close();
        if (!package.IsDisposed) package.Close();
    }
}
