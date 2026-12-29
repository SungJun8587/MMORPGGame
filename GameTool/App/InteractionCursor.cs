using System;
using System.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace Game.Tool;

/// <summary>Consistent pointer feedback for standard WinForms actions, without altering editor canvases.</summary>
internal static class InteractionCursor
{
    private static readonly ConditionalWeakTable<Control, object> Registered = new();
    private static readonly ConditionalWeakTable<ToolStripDropDownItem, object> DropDowns = new();
    private static readonly object Marker = new();
    private static bool installed;

    internal static void Install()
    {
        if (installed) return;
        installed = true;
        // Some forms (including modal tools) are not styled by StudioTheme.
        // Discover them once, then attach newly added controls through ControlAdded.
        Application.Idle += (_, _) =>
        {
            foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
                Apply(form);
        };
    }

    internal static void Apply(Control control)
    {
        if (control.IsDisposed || Registered.TryGetValue(control, out _)) return;
        Registered.Add(control, Marker);

        switch (control)
        {
            case ButtonBase button:
                ApplyAction(button, () => true);
                break;
            case ComboBox combo:
                // Editable combo boxes retain the text-editing cursor.
                Action update = ApplyAction(combo, () => combo.DropDownStyle == ComboBoxStyle.DropDownList);
                combo.DropDownStyleChanged += (_, _) => update();
                break;
            case TabControl tabs:
                ApplyHitArea(tabs, p => IsTabHeader(tabs, p));
                break;
            case ToolStrip strip:
                ApplyHitArea(strip, p => IsActionItem(strip.GetItemAt(p)));
                foreach (ToolStripItem item in strip.Items) RegisterDropDown(item);
                strip.ItemAdded += (_, e) => { if (e.Item != null) RegisterDropDown(e.Item); };
                break;
        }

        // Context menus are not always children of the originating control.
        if (control.ContextMenuStrip != null) Apply(control.ContextMenuStrip);
        control.ContextMenuStripChanged += (_, _) =>
        {
            if (control.ContextMenuStrip != null) Apply(control.ContextMenuStrip);
        };
        control.ControlAdded += (_, e) => { if (e.Control != null) Apply(e.Control); };

        foreach (Control child in control.Controls) Apply(child);
    }

    private static bool IsStandard(Cursor cursor) =>
        cursor.Equals(Cursors.Default) || cursor.Equals(Cursors.Arrow) || cursor.Equals(Cursors.Hand);

    private static Cursor BaseCursor(Control control) =>
        control.Cursor.Equals(Cursors.Hand) ? Cursors.Default : control.Cursor;

    private static bool CanUseHand(Control control) => control.Enabled && !control.UseWaitCursor;

    private static Action ApplyAction(Control control, Func<bool> isAction)
    {
        if (!IsStandard(control.Cursor)) return () => { };
        Cursor original = BaseCursor(control);
        void Update()
        {
            if (control.IsDisposed || !IsStandard(control.Cursor)) return;
            control.Cursor = CanUseHand(control) && isAction() ? Cursors.Hand : original;
        }
        control.EnabledChanged += (_, _) => Update();
        control.MouseEnter += (_, _) => Update();
        Update();
        return Update;
    }

    private static void ApplyHitArea(Control control, Func<Point, bool> isAction)
    {
        if (!IsStandard(control.Cursor)) return;
        Cursor original = BaseCursor(control);
        bool hovering = false;

        void Reset()
        {
            hovering = false;
            if (!control.IsDisposed && control.Cursor.Equals(Cursors.Hand))
                control.Cursor = original;
        }
        void Update(Point point)
        {
            if (control.IsDisposed || !control.IsHandleCreated || !control.Visible) return;
            bool hand = CanUseHand(control) && control.ClientRectangle.Contains(point) && isAction(point);
            if (!hand) { if (hovering) Reset(); return; }
            if (!IsStandard(control.Cursor)) return;
            hovering = true;
            if (!control.Cursor.Equals(Cursors.Hand)) control.Cursor = Cursors.Hand;
        }

        control.MouseEnter += (_, _) => Update(control.PointToClient(Control.MousePosition));
        control.MouseMove += (_, e) => Update(e.Location);
        control.MouseLeave += (_, _) => Reset();
        control.EnabledChanged += (_, _) => { if (!control.Enabled) Reset(); };
        control.VisibleChanged += (_, _) => { if (!control.Visible) Reset(); };
        // Keep content cursors unchanged even when a tab selection changes
        // without a mouse move (e.g. keyboard navigation).
        if (control is TabControl tabs)
            tabs.SelectedIndexChanged += (_, _) =>
            {
                if (tabs.IsHandleCreated && tabs.Visible) Update(tabs.PointToClient(Control.MousePosition));
            };
    }

    private static bool IsTabHeader(TabControl tabs, Point point)
    {
        for (int i = 0; i < tabs.TabCount; i++)
            if (tabs.GetTabRect(i).Contains(point) && tabs.TabPages[i].Enabled)
                return true;
        return false;
    }

    private static bool IsActionItem(ToolStripItem? item) =>
        item is { Enabled: true, Available: true } &&
        (item is ToolStripButton || item is ToolStripDropDownItem ||
         item is ToolStripLabel { IsLink: true });

    private static void RegisterDropDown(ToolStripItem item)
    {
        if (item is not ToolStripDropDownItem dropDown || DropDowns.TryGetValue(dropDown, out _)) return;
        DropDowns.Add(dropDown, Marker);
        // Do not create lazy dropdowns prematurely.
        dropDown.DropDownOpening += (_, _) => Apply(dropDown.DropDown);
    }
}
