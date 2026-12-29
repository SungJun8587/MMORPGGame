using System;
using System.Collections.Generic;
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
    private static readonly HashSet<Control> Registered = new();
    private static bool installed;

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
                if (IsOrdinaryDialog(form) && !form.IsDisposed && !Registered.Contains(form))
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
        if (control.IsDisposed) return;
        if (Registered.Add(control))
        {
            Style(control);
            control.ControlAdded += (_, args) =>
            {
                if (args.Control is { } child) ApplyTree(child);
            };
            control.Disposed += (_, _) => Registered.Remove(control);
        }
        foreach (Control child in control.Controls) ApplyTree(child);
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
