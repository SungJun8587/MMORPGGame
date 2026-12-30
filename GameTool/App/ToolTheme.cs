using System;
using System.Runtime.CompilerServices;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>
/// Central palette for ordinary secondary WinForms windows. The main ToolHome
/// and custom-drawn graphics are never recolored. Re-applies on first show,
/// after dialog constructors finish their own StudioTheme configuration.
/// </summary>
internal static class ToolTheme
{
    private static readonly Color Window = Color.FromArgb(232, 238, 245);
    private static readonly Color Panel = Color.FromArgb(246, 249, 252);
    private static readonly Color Ink = Color.FromArgb(38, 52, 69);
    private static readonly Color Border = Color.FromArgb(202, 213, 226);
    private static readonly Color Selected = Color.FromArgb(211, 229, 248);
    private static readonly Color Header = Color.FromArgb(220, 230, 241);
    private static readonly Color Alternating = Color.FromArgb(242, 246, 250);
    private static readonly ConditionalWeakTable<Control, object> Registered = new();
    private static readonly ConditionalWeakTable<Button, object> PrimaryButtons = new();
    private static bool installed;

    internal static void MarkPrimary(Button button)
    {
        PrimaryButtons.GetValue(button, _ => new object());
        if (button.FindForm() is Form form && IsOrdinaryDialog(form))
            StylePrimaryButton(button);
    }

    private static void StylePrimaryButton(Button button)
    {
        button.BackColor = Color.FromArgb(37, 99, 165);
        button.ForeColor = Color.White;
        button.FlatAppearance.BorderColor = Color.FromArgb(27, 76, 130);
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(29, 82, 143);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(23, 65, 112);
    }

    public static void Install()
    {
        if (installed) return;
        installed = true;
        // Discover newly opened forms without repainting every control on every idle.
        // ApplyTree registers each control only once; newly added children are
        // styled by ControlAdded. Custom graphics editors retain their own palette.
        Application.Idle += (_, _) =>
        {
            foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
                if (IsOrdinaryDialog(form) && !form.IsDisposed && !Registered.TryGetValue(form, out _))
                    Apply(form);
        };
    }

    internal static bool IsOrdinaryDialog(Form form)
    {
        if (form is ToolHome) return false;
        // WorldExplorer paints its own map and editor chrome. Never recolor
        // it or its descendants via the global secondary-window theme.
        return form.GetType().Name != "WorldExplorer";
    }

    public static void Apply(Control root)
    {
        InteractionCursor.Apply(root);
        if (root.IsDisposed || root is ToolHome) return;
        Form? form = root as Form ?? root.FindForm();
        if (form is ToolHome || (form != null && !IsOrdinaryDialog(form)))
            return;
        ApplyTree(root);
    }

    private static void ApplyTree(Control control)
    {
        if (control.IsDisposed || (control is Form formControl && !IsOrdinaryDialog(formControl))) return;
        if (!Registered.TryGetValue(control, out _))
        {
            Registered.Add(control, new object());
            Style(control);
            if (control is Form form)
                form.Shown += (_, _) => RefreshStandardColors(form);
            control.ControlAdded += (_, args) =>
            {
                if (args.Control is { } child) ApplyTree(child);
            };

        }
        foreach (Control child in control.Controls) ApplyTree(child);
    }

    private static void RefreshStandardColors(Control control)
    {
        if (control.IsDisposed || (control is Form formControl && !IsOrdinaryDialog(formControl))) return;
        if (control.GetType() == typeof(Label))
        {
            // Late constructor styling may have inherited a dark-theme muted color.
            Color c = control.ForeColor;
            Color background = control.BackColor;
            for (Control? parent = control.Parent; background.A == 0 && parent != null; parent = parent.Parent)
                background = parent.BackColor;
            if (0.2126 * background.R + 0.7152 * background.G + 0.0722 * background.B > 165 &&
                0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B > 135)
                control.ForeColor = Ink;
        }
        if (control is Button button && PrimaryButtons.TryGetValue(button, out _))
            StylePrimaryButton(button);
        foreach (Control child in control.Controls) RefreshStandardColors(child);
    }

    internal static void DrawWorkspaceTab(TabControl tabs, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= tabs.TabPages.Count) return;
        bool selected = tabs.SelectedIndex == e.Index;
        Rectangle r = tabs.GetTabRect(e.Index);
        using var background = new SolidBrush(selected ? Color.White : Header);
        e.Graphics.FillRectangle(background, r);
        if (selected && r.Width > 6)
        {
            using var accent = new SolidBrush(Color.FromArgb(39, 111, 192));
            e.Graphics.FillRectangle(accent, r.Left + 3, r.Bottom - 4, r.Width - 6, 4);
        }
        using var font = new Font(tabs.Font.FontFamily, Math.Max(9F, tabs.Font.SizeInPoints), selected ? FontStyle.Bold : FontStyle.Regular);
        if (r.Width <= 10 || r.Height <= 8) return;
        var caption = Rectangle.Inflate(r, -5, -3);
        TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, font, caption,
            selected ? Color.FromArgb(28, 92, 166) : Ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        if ((e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(r, -3, -4));
    }

    private static void Style(Control control)
    {
        Type type = control.GetType();
        // Explicit standard types protect custom map, GL and image controls.
        if (control is Form)
        {
            control.BackColor = Window;
            control.ForeColor = Ink;
        }
        else if (type == typeof(Panel) || type == typeof(FlowLayoutPanel)
            || type == typeof(TableLayoutPanel) || type == typeof(SplitContainer)
            || type == typeof(SplitterPanel))
        {
            control.BackColor = Window;
            control.ForeColor = Ink;
        }
        else if (type == typeof(TabControl) || type == typeof(TabPage)
            || type == typeof(GroupBox))
        {
            control.BackColor = Panel;
            control.ForeColor = Ink;
        }
        else if (type == typeof(Label) || type == typeof(CheckBox)
            || type == typeof(RadioButton))
        {
            control.ForeColor = Ink;
            // Explicitly set label backgrounds: inherited dark panels can otherwise
            // leave dark text unreadable. Transparent labels inherit light parents.
            if (type == typeof(Label) && control.BackColor != Color.Transparent)
                control.BackColor = Panel;
        }
        else if (type == typeof(Button))
        {
            var button = (Button)control;
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Panel;
            button.ForeColor = Ink;
            button.FlatAppearance.BorderColor = Border;
            button.FlatAppearance.MouseOverBackColor = Selected;
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(184, 206, 229);
            if (PrimaryButtons.TryGetValue(button, out _)) StylePrimaryButton(button);
        }
        else if (type == typeof(TextBox) || type == typeof(RichTextBox)
            || type == typeof(ListBox) || type == typeof(ComboBox)
            || type == typeof(NumericUpDown) || type == typeof(TreeView)
            || type == typeof(ListView))
        {
            control.BackColor = Color.White;
            control.ForeColor = Ink;
        }
        else if (type == typeof(DataGridView))
        {
            var grid = (DataGridView)control;
            grid.BackgroundColor = Panel;
            grid.GridColor = Border;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Header;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Ink;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Header;
            grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Ink;
            grid.RowHeadersDefaultCellStyle.BackColor = Panel;
            grid.RowHeadersDefaultCellStyle.ForeColor = Ink;
            grid.DefaultCellStyle.BackColor = Color.White;
            grid.DefaultCellStyle.ForeColor = Ink;
            grid.DefaultCellStyle.SelectionBackColor = Selected;
            grid.DefaultCellStyle.SelectionForeColor = Ink;
            grid.AlternatingRowsDefaultCellStyle.BackColor = Alternating;
            grid.AlternatingRowsDefaultCellStyle.ForeColor = Ink;
        }
        else if (control is StatusStrip strip)
        {
            strip.BackColor = Panel;
            strip.ForeColor = Ink;
            foreach (ToolStripItem item in strip.Items)
            {
                item.BackColor = Panel;
                item.ForeColor = Ink;
            }
        }
        else if (control is ToolStrip strip2)
        {
            strip2.BackColor = Panel;
            strip2.ForeColor = Ink;
            foreach (ToolStripItem item in strip2.Items)
            {
                item.BackColor = Panel;
                item.ForeColor = Ink;
            }
        }
    }
}
