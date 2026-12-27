using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Groups existing diagnostic actions without replacing their implementation.</summary>
internal sealed class DiagnosticCenterDialog : Form
{
    internal sealed record TaskEntry(string Title, Action Execute, bool RequiresGameData);

    internal DiagnosticCenterDialog(IReadOnlyList<TaskEntry> tasks, Func<bool> hasGameData)
    {
        Text = "통합 진단 센터";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(690, 480);
        Size = new Size(840, 650);
        AutoScaleMode = AutoScaleMode.Dpi;

        var title = new Label
        {
            Dock = DockStyle.Top, Height = 54, Padding = new Padding(16, 12, 12, 5),
            Text = "통합 진단 센터 — 기존 검증 도구를 선택해 실행합니다.",
            Font = new Font((SystemFonts.MessageBoxFont ?? Control.DefaultFont).FontFamily, 11, FontStyle.Bold)
        };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var world = CreateTab(tabs, "월드·데이터");
        var system = CreateTab(tabs, "환경·스크립트");
        foreach (var task in tasks)
        {
            var page = IsSystemTask(task.Title) ? system : world;
            var button = new Button
            {
                Dock = DockStyle.Top, Height = 48, Margin = new Padding(6),
                Text = task.Title, TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true, UseVisualStyleBackColor = true
            };
            button.Click += (_, _) =>
            {
                if (task.RequiresGameData && !hasGameData())
                {
                    MessageBox.Show(this, "GameData 경로를 먼저 적용하세요.", "진단 실행",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                try { task.Execute(); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "진단 실행 오류",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            // Reverse docking order to preserve original menu order.
            page.Controls.Add(button);
            page.Controls.SetChildIndex(button, 0);
        }
        Controls.Add(tabs);
        Controls.Add(title);
    }

    private static Panel CreateTab(TabControl tabs, string label)
    {
        var page = new TabPage(label);
        var panel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12) };
        page.Controls.Add(panel);
        tabs.TabPages.Add(page);
        return panel;
    }

    private static bool IsSystemTask(string title) =>
        title.Contains("Tools", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("환경") || title.Contains("스크립트") ||
        title.Contains("GameTool") || title.Contains("아틀라스");
}
