using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Keyboard-first tool launcher. It never invokes actions until the user confirms.</summary>
internal sealed class ToolCommandPalette : Form
{
    private readonly TextBox query = new() { Dock = DockStyle.Top, Height = 36, PlaceholderText = "도구 이름 검색...", AccessibleName = "명령 검색" };
    private readonly ListBox results = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "검색 결과" };
    private readonly Label hint = new() { Dock = DockStyle.Bottom, Height = 30, Text = "↑ ↓ 선택   Enter 실행   Esc 닫기", TextAlign = ContentAlignment.MiddleLeft };
    private readonly string[] titles;
    private readonly HashSet<string> favorites;
    private readonly Dictionary<string, int> recentRanks;
    internal string? SelectedTool { get; private set; }

    internal ToolCommandPalette(IEnumerable<string> available, IEnumerable<string> pinned, IEnumerable<string> recent)
    {
        titles = available.Distinct(StringComparer.Ordinal).ToArray();
        favorites = new HashSet<string>(pinned, StringComparer.Ordinal);
        recentRanks = recent.Select((name, index) => (name, index))
            .GroupBy(x => x.name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().index, StringComparer.Ordinal);
        Text = "GameTool | 명령 팔레트";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(630, 470);
        MinimumSize = new Size(420, 300);
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        KeyPreview = true;
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14) };
        body.Controls.Add(results);
        body.Controls.Add(hint);
        body.Controls.Add(query);
        Controls.Add(body);
        query.TextChanged += (_, _) => RefreshResults();
        query.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
            {
                if (results.Items.Count > 0)
                    results.SelectedIndex = Math.Clamp(results.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1), 0, results.Items.Count - 1);
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter) { Confirm(); e.SuppressKeyPress = true; }
        };
        results.DoubleClick += (_, _) => Confirm();
        results.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { Confirm(); e.SuppressKeyPress = true; } };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
        Shown += (_, _) => { query.Focus(); RefreshResults(); };
        StudioTheme.Apply(this);
        StudioTheme.StyleSecondary(hint);
        results.Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
        results.ItemHeight = Math.Max(results.ItemHeight, 23);
        query.Font = new Font("Segoe UI", 11F, FontStyle.Regular, GraphicsUnit.Point);
        query.AccessibleDescription = "도구 이름을 입력한 후 Enter로 실행";
    }

    private void RefreshResults()
    {
        var words = query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = titles.Where(t => words.All(w => t.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => favorites.Contains(t))
            .ThenBy(t => recentRanks.TryGetValue(t, out int rank) ? rank : int.MaxValue)
            .ThenBy(t => t, StringComparer.CurrentCulture).Take(80);
        results.BeginUpdate();
        try
        {
            results.Items.Clear();
            foreach (var title in matches) results.Items.Add(new CommandItem(title, favorites.Contains(title)));
            if (results.Items.Count > 0) results.SelectedIndex = 0;
        }
        finally { results.EndUpdate(); }
        hint.Text = $"검색 결과 {results.Items.Count}개    ↑ ↓ 선택   Enter 실행   Esc 닫기";
    }

    private void Confirm()
    {
        if (results.SelectedItem is not CommandItem item) return;
        SelectedTool = item.Title;
        DialogResult = DialogResult.OK;
        Close();
    }

    private sealed class CommandItem
    {
        internal string Title { get; }
        private readonly bool favorite;
        internal CommandItem(string title, bool favorite) { Title = title; this.favorite = favorite; }
        public override string ToString() => favorite ? "★  " + Title : "     " + Title;
    }
}
