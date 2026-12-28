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
        "서버 패키지 생성·검증", "서버 배포 스크립트", "원격 서버 관리 (ServerFleet)"
    };

    private static readonly string[] Descriptions =
    {
        "서버 실행 파일 패키지를 생성하고 필수 파일과 폴더 구조를 검사합니다.",
        "기존 서버 배포 및 운영 스크립트를 실행하고 결과를 확인합니다.",
        "원격 서버 목록, 배포, 실행 상태와 제어 기능을 관리합니다."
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
            new ScriptOperationsDialog(repositoryRoot, true),
            new ServerFleetDialog(repositoryRoot)
        };

        var heading = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Color.FromArgb(247, 249, 252) };
        heading.Controls.Add(new Label { Text = "패키지 생성부터 원격 서버 운영까지 한 화면에서 관리합니다.", Dock = DockStyle.Bottom, Height = 23, ForeColor = Color.FromArgb(104, 116, 132), Padding = new Padding(18, 0, 0, 0) });
        heading.Controls.Add(new Label { Text = "서버 배포 관리", Dock = DockStyle.Top, Height = 40, ForeColor = Color.FromArgb(34, 49, 68), Font = new Font("맑은 고딕", 14F, FontStyle.Bold), Padding = new Padding(17, 8, 0, 0) });
        tabs.DrawItem += (_, e) =>
        {
            bool selected = e.Index == tabs.SelectedIndex;
            var rect = tabs.GetTabRect(e.Index);
            using var bg = new SolidBrush(selected ? Color.White : Color.FromArgb(241, 244, 248));
            e.Graphics.FillRectangle(bg, rect);
            if (selected)
            {
                using var accent = new SolidBrush(Color.FromArgb(39, 111, 192));
                e.Graphics.FillRectangle(accent, rect.Left + 3, rect.Bottom - 4, rect.Width - 6, 4);
            }
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text,
                new Font("맑은 고딕", 10F, FontStyle.Bold), rect,
                selected ? Color.FromArgb(28, 92, 166) : Color.FromArgb(75, 88, 104),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
        for (int i = 0; i < Titles.Length; i++)
        {
            var page = new TabPage(Titles[i]) { BackColor = Color.White, Padding = new Padding(0) };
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
