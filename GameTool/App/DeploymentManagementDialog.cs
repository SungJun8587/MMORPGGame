using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

internal enum DeploymentManagementSection { Server, Client, Release, Patch }

/// <summary>Navigation only: preserves the original dialogs, scripts and confirmation steps.</summary>
internal sealed class DeploymentManagementDialog : Form
{
    internal DeploymentManagementDialog(DeploymentManagementSection section, string repositoryRoot, string gameDataRoot)
    {
        Text = section switch
        {
            DeploymentManagementSection.Server => "서버 배포 관리",
            DeploymentManagementSection.Client => "클라이언트 배포 관리",
            DeploymentManagementSection.Release => "정식 릴리스 관리",
            _ => "개발 패치 내보내기"
        };
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(650, 390);
        Size = new Size(820, 520);

        var heading = new Label
        {
            Dock = DockStyle.Top, Height = 75, Padding = new Padding(16, 12, 12, 4),
            Text = Text + Environment.NewLine + "작업을 선택하면 기존 도구가 열립니다. 배포나 파일 변경은 자동으로 실행되지 않습니다.",
            Font = new Font(Font.FontFamily, 10, FontStyle.Bold)
        };
        var content = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(16, 10, 16, 10)
        };
        void Add(string title, string description, Func<Form> factory)
        {
            var button = new Button
            {
                Width = 720, Height = 74, Margin = new Padding(0, 0, 0, 10),
                Text = title + Environment.NewLine + description,
                TextAlign = ContentAlignment.MiddleLeft,
                AccessibleDescription = description,
                AutoEllipsis = true
            };
            button.Click += (_, _) =>
            {
                try { using var dialog = factory(); dialog.ShowDialog(this); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            };
            content.Controls.Add(button);
        }
        switch (section)
        {
            case DeploymentManagementSection.Server:
                Add("서버 패키지 생성·검증", "서버 배포 패키지 구성 및 구조 검사", () => new ServerPackageManagerDialog(repositoryRoot));
                Add("서버 배포 스크립트", "기존 전체 서버 배포 스크립트 실행", () => new ScriptOperationsDialog(repositoryRoot, true));
                Add("원격 서버 관리 (ServerFleet)", "등록된 원격 서버 배포·실행·상태 확인", () => new ServerFleetDialog(repositoryRoot));
                break;
            case DeploymentManagementSection.Client:
                Add("클라이언트 런처 배포", "GameViewer 런처 배포 패키지 생성", () => new LauncherPublishDialog(repositoryRoot));
                break;
            case DeploymentManagementSection.Release:
                Add("정식 릴리스 배포", "공식 서버·클라이언트 배포 절차", () => new OfficialPublishDialog());
                Add("Release 패키지 생성·검증", "Release 게시 및 SHA-256 무결성 검사 (GameData 경로 필요)",
                    () => new DeploymentPackageDialog(gameDataRoot));
                break;
            case DeploymentManagementSection.Patch:
                Add("GameTool 패치 파일 내보내기", "변경 파일을 원래 상대 경로로 ZIP에 저장하고 무결성 확인", () => new PatchExportDialog());
                break;
        }
        content.Resize += (_, _) =>
        {
            int width = Math.Max(300, content.ClientSize.Width - content.Padding.Horizontal - 22);
            foreach (Control control in content.Controls) control.Width = width;
        };
        Controls.Add(content);
        Controls.Add(heading);
    }
}
