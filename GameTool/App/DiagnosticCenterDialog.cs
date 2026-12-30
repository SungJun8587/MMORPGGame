using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Diagnostic tools hosted in one window, without intermediate launcher dialogs.</summary>
internal sealed class DiagnosticCenterDialog : Form
{
    internal sealed record TaskEntry(string Title, Func<Form> CreateView, bool RequiresGameData);
    private readonly Dictionary<TaskEntry, Form> opened = new();
    private readonly Func<bool> hasGameData;
    private bool closing;
    private readonly TabControl categories = new() { Dock = DockStyle.Fill, DrawMode = TabDrawMode.OwnerDrawFixed, ShowToolTips = true, SizeMode = TabSizeMode.Fixed, ItemSize = new Size(184, 34) };

    internal DiagnosticCenterDialog(IReadOnlyList<TaskEntry> tasks, Func<bool> hasGameData)
    {
        this.hasGameData = hasGameData;
        Text = "통합 진단 센터";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(960, 640);
        Size = new Size(1320, 830);
        Font = new Font("맑은 고딕", 9F);

        var header = new Panel { Dock = DockStyle.Top, Height = 70, BackColor = Color.FromArgb(247, 249, 252) };
        header.Controls.Add(new Label { Dock = DockStyle.Bottom, Height = 23, Text = "상단 탭에서 분류를 선택한 후 진단 도구를 선택하세요. 도구는 같은 창에서 열립니다.", ForeColor = Color.FromArgb(104, 116, 132), Padding = new Padding(18, 0, 0, 0) });
        header.Controls.Add(new Label { Dock = DockStyle.Top, Height = 41, Text = "통합 진단 센터", ForeColor = Color.FromArgb(34, 49, 68), Font = new Font("맑은 고딕", 14F, FontStyle.Bold), Padding = new Padding(17, 8, 0, 0) });
        categories.DrawItem += (_, e) => DrawTab(categories, e);
        var world = AddCategory("월드·데이터");
        var system = AddCategory("환경·스크립트");
        foreach (var task in tasks)
        {
            var category = IsSystemTask(task.Title) ? system : world;
            var tab = new TabPage(task.Title) { ToolTipText = task.Title, BackColor = Color.White };
            tab.Tag = task;
            category.TabPages.Add(tab);
            tab.Enter += (_, _) => OpenTask(task, tab);
        }
        categories.SelectedIndexChanged += (_, _) => ActivateCurrent();
        Controls.Add(categories);
        Controls.Add(header);
        Shown += (_, _) => ActivateCurrent();
        FormClosing += (_, e) =>
        {
            closing = true;
            try
            {
                // A hidden embedded form can still be busy. Visibility is not a close result.
                foreach (var item in opened.ToArray())
                {
                    if (!item.Value.IsDisposed) item.Value.Close();
                    if (!item.Value.IsDisposed)
                    {
                        e.Cancel = true;
                        break;
                    }
                    opened.Remove(item.Key);
                }
            }
            finally
            {
                if (e.Cancel)
                {
                    closing = false;
                    if (IsHandleCreated && !IsDisposed)
                        BeginInvoke(new Action(() => { if (!IsDisposed && !closing) ActivateCurrent(); }));
                }
            }
        };
    }

    private TabControl AddCategory(string title)
    {
        var page = new TabPage(title) { ToolTipText = title, BackColor = Color.White };
        var inner = new TabControl { Dock = DockStyle.Fill, Multiline = true, DrawMode = TabDrawMode.OwnerDrawFixed, ShowToolTips = true, ItemSize = new Size(174, 32), SizeMode = TabSizeMode.Fixed };
        inner.DrawItem += (_, e) => DrawTab(inner, e);
        inner.SelectedIndexChanged += (_, _) => Activate(inner);
        page.Controls.Add(inner);
        categories.TabPages.Add(page);
        return inner;
    }

    private static void DrawTab(TabControl control, DrawItemEventArgs e) => ToolTheme.DrawWorkspaceTab(control, e);

    private void ActivateCurrent()
    {
        if (categories.SelectedTab?.Controls.Count > 0 && categories.SelectedTab.Controls[0] is TabControl inner)
            Activate(inner);
    }

    private void Activate(TabControl inner)
    {
        if (closing || IsDisposed || Disposing || inner.SelectedTab == null) return;
        if (inner.SelectedTab.Tag is TaskEntry entry) OpenTask(entry, inner.SelectedTab);
    }

    private static void ClearPage(TabPage page)
    {
        foreach (Control old in page.Controls.Cast<Control>().ToArray())
            old.Dispose();
        page.Controls.Clear();
    }

    private void OpenTask(TaskEntry task, TabPage page)
    {
        if (closing || IsDisposed || Disposing || page.IsDisposed) return;
        if (opened.TryGetValue(task, out var previous))
        {
            if (!previous.IsDisposed) { if (!previous.Visible) previous.Show(); return; }
            opened.Remove(task);
        }
        if (task.RequiresGameData && !hasGameData())
        {
            ClearPage(page);
            page.Controls.Add(new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                Text = "GameData 경로를 먼저 적용한 후 이 탭을 다시 선택하세요.", ForeColor = Color.FromArgb(140, 65, 20) });
            return;
        }
        Form? view = null;
        try
        {
            view = task.CreateView();
            view.TopLevel = false;
            view.FormBorderStyle = FormBorderStyle.None;
            view.Dock = DockStyle.Fill;
            ClearPage(page);
            page.Controls.Add(view);
            opened.Add(task, view);
            view.Show();
        }
        catch (Exception ex)
        {
            opened.Remove(task);
            view?.Dispose();
            ClearPage(page);
            page.Controls.Add(new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                Text = "진단 도구 초기화 실패: " + ex.GetType().Name + "\n다른 탭으로 이동한 후 다시 선택하세요." });
        }
    }

    private static bool IsSystemTask(string title) =>
        title.Contains("Tools", StringComparison.OrdinalIgnoreCase) ||
        title.Contains("환경") || title.Contains("스크립트") ||
        title.Contains("GameTool") || title.Contains("아틀라스");
}
