using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Single-window deployment workspace with prominent, persistent navigation.</summary>
internal sealed class ServerDeploymentWorkspaceDialog : Form
{
    private readonly Form[] hosted;
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, SizeMode = TabSizeMode.Fixed, ItemSize = new Size(218, 34), DrawMode = TabDrawMode.OwnerDrawFixed };
    private bool closing;

    private static readonly string[] Titles =
    {
        "서버 패키지 생성·검증", "서버 배포 스크립트"
    };

    internal ServerDeploymentWorkspaceDialog(string repositoryRoot)
    {
        Text = "서버 배포 관리";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1330, 820);
        MinimumSize = new Size(1020, 640);

        hosted = new Form[]
        {
            new ServerPackageManagerDialog(repositoryRoot),
            new ScriptOperationsDialog(repositoryRoot, true)
        };

        var heading = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.FromArgb(247, 249, 252) };
        heading.Controls.Add(new Label { Text = "서버 패키지 생성·검증 및 배포 스크립트 관리 | 원격 서버 배포·실행은 서버 관리 > 원격 서버 관리 (ServerFleet)에서 수행합니다.", Dock = DockStyle.Bottom, Height = 23, ForeColor = Color.FromArgb(104, 116, 132), Padding = new Padding(18, 0, 0, 0) });
        heading.Controls.Add(new Label { Text = "서버 배포 관리", Dock = DockStyle.Top, Height = 40, ForeColor = Color.FromArgb(34, 49, 68), Font = new Font("맑은 고딕", 14F, FontStyle.Bold), Padding = new Padding(17, 8, 0, 0) });
        tabs.ShowToolTips = true;
        tabs.DrawItem += (_, e) => ToolTheme.DrawWorkspaceTab(tabs, e);
        for (int i = 0; i < Titles.Length; i++)
        {
            var page = new TabPage(Titles[i]) { ToolTipText = Titles[i], BackColor = Color.White, Padding = new Padding(0) };
            tabs.TabPages.Add(page);
        }
        Controls.Add(tabs);
        Controls.Add(heading);

        foreach (var view in hosted)
        {
            view.TopLevel = false;
            view.FormBorderStyle = FormBorderStyle.None;
            view.Dock = DockStyle.Fill;
            view.StartPosition = FormStartPosition.Manual;
            tabs.TabPages[Array.IndexOf(hosted, view)].Controls.Add(view);
            // A hosted form must be shown; hiding every view leaves blank tabs.
            view.Show();
        }

        Font = new Font("맑은 고딕", 9F);
        BackColor = Color.White;
        // An embedded tool can close itself after cancellation or completion.
        // Never leave the outer workspace as an empty, unusable window.
        foreach (var view in hosted)
        {
            view.FormClosed += (_, _) =>
            {
                if (closing || IsDisposed || Disposing) return;
                if (IsHandleCreated)
                    BeginInvoke(new Action(() => { if (!IsDisposed && !closing) Close(); }));
            };
        }
        tabs.SelectedIndexChanged += (_, _) => ActivateSelectedView();
        Shown += (_, _) => ActivateSelectedView();
        tabs.SelectedIndex = 0;
        FormClosing += OnWorkspaceClosing;
    }

    private void ActivateSelectedView()
    {
        if (tabs.SelectedIndex < 0 || tabs.SelectedIndex >= hosted.Length) return;
        var view = hosted[tabs.SelectedIndex];
        if (view.IsDisposed) { Close(); return; }
        if (!view.Visible) view.Show();
        view.BringToFront();
    }

    private void OnWorkspaceClosing(object? sender, FormClosingEventArgs e)
    {
        if (closing) return;
        // Do not partially dispose a tab while the other one is publishing or hashing.
        if ((hosted[0] is ServerPackageManagerDialog package && package.IsWorkRunning) ||
            (hosted[1] is ScriptOperationsDialog script && script.IsWorkRunning))
        {
            e.Cancel = true;
            (hosted[0] as ServerPackageManagerDialog)?.RequestCancel();
            (hosted[1] as ScriptOperationsDialog)?.RequestCancel();
            MessageBox.Show(this, "진행 중인 작업에 취소를 요청했습니다. 종료 후 창을 다시 닫아 주세요.", "서버 배포 관리");
            return;
        }
        closing = true;
        foreach (var view in hosted)
        {
            if (view.IsDisposed) continue;
            view.Close();
            if (!view.IsDisposed && view.Visible)
            {
                e.Cancel = true;
                closing = false;
                return;
            }
        }
        closing = true;
    }
}
