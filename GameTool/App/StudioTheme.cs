using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Shared, DPI-aware visual language for the GameTool Windows Forms surfaces.</summary>
internal static class StudioTheme
{
    internal static readonly Color Background = Color.FromArgb(22, 27, 34);
    internal static readonly Color Panel = Color.FromArgb(32, 39, 49);
    internal static readonly Color Surface = Color.FromArgb(40, 49, 61);
    internal static readonly Color Accent = Color.FromArgb(100, 190, 235);
    internal static readonly Color Foreground = Color.FromArgb(230, 235, 241);
    internal static readonly Color Muted = Color.FromArgb(163, 177, 194);
    internal static readonly Color Border = Color.FromArgb(65, 78, 94);

    internal static void Apply(Control control)
    {
        InteractionCursor.Apply(control);
        // A single palette owner for secondary forms: no dark/light double pass.
        if (control is Form dialog && dialog is not ToolHome)
        {
            if (ToolTheme.IsOrdinaryDialog(dialog))
                ToolTheme.Apply(dialog);
            return;
        }
        // A child of an ordinary dialog belongs to ToolTheme, not the dark
        // StudioTheme. Avoid a second pass overwriting its light palette.
        Form? owner = control.FindForm();
        if (owner != null && owner is not ToolHome && ToolTheme.IsOrdinaryDialog(owner))
        {
            ToolTheme.Apply(control);
            return;
        }
        if (control is Form form)
        {
            form.BackColor = Background;
            form.ForeColor = Foreground;
            form.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        }
        else
        {
            control.BackColor = control is TextBoxBase or ListBox or TreeView or ListView ? Background : Panel;
            if (control.ForeColor != Accent) control.ForeColor = Foreground;
        }
        if (control is Button button)
        {
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Border;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.MouseOverBackColor = Surface;
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(55, 75, 94);
            button.Padding = new Padding(7, 2, 7, 2);
        }
        if (control is TextBoxBase text) text.BorderStyle = BorderStyle.FixedSingle;
        if (control is ListBox list)
        {
            list.BorderStyle = BorderStyle.FixedSingle;
            list.IntegralHeight = false;
        }
        if (control is SplitContainer split)
        {
            split.BackColor = Border;
            split.Panel1.BackColor = Panel;
            split.Panel2.BackColor = Panel;
        }
        if (control is StatusStrip strip)
        {
            strip.RenderMode = ToolStripRenderMode.System;
            strip.BackColor = Background;
            strip.ForeColor = Muted;
        }
        foreach (Control child in control.Controls) Apply(child);
    }

    internal static void StylePrimary(Button button)
    {
        if (button.FindForm() is Form form && ToolTheme.IsOrdinaryDialog(form))
        {
            ToolTheme.MarkPrimary(button);
            return;
        }
        ToolTheme.MarkPrimary(button);
        button.BackColor = Color.FromArgb(42, 91, 119);
        button.FlatAppearance.BorderColor = Accent;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(53, 110, 141);
        button.ForeColor = Color.White;
    }

    internal static void StyleSecondary(Label label)
    {
        label.ForeColor = Muted;
    }
}
