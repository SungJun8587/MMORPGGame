using System.Drawing;
using System.Windows.Forms;

namespace Game.Tool;

internal static class StudioTheme
{
    internal static readonly Color Background = Color.FromArgb(24, 29, 34);
    internal static readonly Color Panel = Color.FromArgb(35, 40, 47);
    internal static readonly Color Accent = Color.FromArgb(100, 190, 235);
    internal static readonly Color Foreground = Color.Gainsboro;

    internal static void Apply(Control control)
    {
        control.BackColor = control is TextBoxBase || control is ListBox ? Background : Panel;
        if (control.ForeColor != Accent) control.ForeColor = Foreground;
        if (control is Button button)
        {
            button.Cursor = Cursors.Hand;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Color.FromArgb(75, 85, 99);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(52, 65, 80);
        }
        if (control is TextBoxBase text) text.BorderStyle = BorderStyle.FixedSingle;
        if (control is ListBox list) list.BorderStyle = BorderStyle.FixedSingle;
        foreach (Control child in control.Controls) Apply(child);
    }
}
