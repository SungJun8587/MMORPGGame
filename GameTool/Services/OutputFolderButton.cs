using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Common read-only navigation to a local output directory. Never creates it.</summary>
internal static class OutputFolderButton
{
    public static Button Create(Func<string?> getFolder, string title = "폴더 열기")
    {
        var button = new Button { Text = title, AutoSize = true, AccessibleDescription = "출력 폴더를 Windows 파일 탐색기로 열기" };
        button.Click += (_, _) => Open(button.FindForm(), getFolder);
        return button;
    }

    // A path field and its action remain together when a containing FlowLayoutPanel wraps.
    public static TableLayoutPanel WithPath(TextBox field, bool fill = true, Button? extra = null)
    {
        int width = field.Width + 110 + (extra == null ? 0 : 145);
        var panel = new TableLayoutPanel
        {
            ColumnCount = extra == null ? 2 : 3, RowCount = 1, Height = 32,
            Width = width, Margin = new Padding(3), Padding = Padding.Empty,
            Dock = fill ? DockStyle.Fill : DockStyle.None
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        if (extra != null) panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        field.Dock = DockStyle.None;
        field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        panel.Controls.Add(field, 0, 0);
        var open = Create(() => field.Text);
        open.Dock = DockStyle.Fill;
        panel.Controls.Add(open, 1, 0);
        if (extra != null) { extra.Dock = DockStyle.Fill; panel.Controls.Add(extra, 2, 0); }
        return panel;
    }

    private static void Open(IWin32Window? owner, Func<string?> getFolder)
    {
        try
        {
            string? input = getFolder();
            if (string.IsNullOrWhiteSpace(input))
            {
                MessageBox.Show(owner, "출력 폴더를 먼저 지정하거나 결과물을 생성하세요.", "폴더 열기", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string requested = Path.GetFullPath(input.Trim());
            string? actual = requested;
            if (!Directory.Exists(requested))
            {
                // New publish directories must not be created by the navigation button.
                actual = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(requested));
                while (actual != null && !Directory.Exists(actual))
                    actual = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(actual));
                if (actual == null)
                {
                    MessageBox.Show(owner, "출력 폴더 또는 상위 폴더를 찾을 수 없습니다.\n" + requested,
                        "폴더 열기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (MessageBox.Show(owner, "출력 폴더가 아직 존재하지 않습니다.\n" + requested +
                    "\n\n존재하는 상위 폴더를 열까요?\n" + actual, "폴더 열기",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            // Recheck before opening. Use an argument list, not a shell command string.
            if (!Directory.Exists(actual)) throw new DirectoryNotFoundException(actual);
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var info = new ProcessStartInfo(explorer) { UseShellExecute = false };
            info.ArgumentList.Add(actual);
            using var process = Process.Start(info);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, "폴더를 열 수 없습니다.\n" + ex.Message,
                "폴더 열기", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
