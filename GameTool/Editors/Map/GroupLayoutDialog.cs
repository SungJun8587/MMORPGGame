using System;
using System.Drawing;
using System.Windows.Forms;

namespace Game.MapEditor;

internal sealed class GroupLayoutDialog : Form
{
    public int Mode => mode.SelectedIndex;
    public float Spacing => (float)spacing.Value;
    public float RotationRange => (float)rotation.Value;
    public float ScaleRange => (float)scale.Value;
    public int Seed => (int)seed.Value;
    private readonly ComboBox mode = new() { DropDownStyle=ComboBoxStyle.DropDownList, Dock=DockStyle.Fill };
    private readonly NumericUpDown spacing = new() { Minimum=1, Maximum=100000, DecimalPlaces=1, Dock=DockStyle.Fill };
    private readonly NumericUpDown rotation = new() { Maximum=180, Value=15, Dock=DockStyle.Fill };
    private readonly NumericUpDown scale = new() { Maximum=90, Value=10, Dock=DockStyle.Fill };
    private readonly NumericUpDown seed = new() { Maximum=int.MaxValue, Value=1, Dock=DockStyle.Fill };
    public GroupLayoutDialog(int count, float tileSize)
    {
        Text=$"Group layout — {count} objects"; ClientSize=new Size(480,320);
        StartPosition=FormStartPosition.CenterScreen; FormBorderStyle=FormBorderStyle.FixedDialog;
        MaximizeBox=false; MinimizeBox=false; AutoScaleMode=AutoScaleMode.Dpi;
        var grid=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=7, Padding=new Padding(12) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,45)); grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,55));
        for(int i=0;i<7;i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent,100f/7));
        void Add(string label, Control control,int row) { grid.Controls.Add(new Label { Text=label, AutoSize=true, Anchor=AnchorStyles.Left },0,row); grid.Controls.Add(control,1,row); }
        mode.Items.AddRange(new object[]{"Align X (first selected)","Align Y (first selected)","Space along X", "Space along Y", "Randomize rotation / scale"}); mode.SelectedIndex=0;
        spacing.Value=(decimal)Math.Clamp(tileSize,1f,100000f);
        Add("Operation",mode,0); Add("Anchor spacing (world units)",spacing,1); Add("Rotation variation (+/- degrees)",rotation,2); Add("Scale variation (+/- percent)",scale,3); Add("Random seed",seed,4);
        var note=new Label { Text="Anchor positions only; sprite overlap is not checked.", Dock=DockStyle.Fill }; grid.Controls.Add(note,0,5); grid.SetColumnSpan(note,2);
        var ok=new Button { Text="Apply", DialogResult=DialogResult.OK,Dock=DockStyle.Fill }; var cancel=new Button { Text="Cancel",DialogResult=DialogResult.Cancel,Dock=DockStyle.Fill };
        grid.Controls.Add(cancel,0,6); grid.Controls.Add(ok,1,6); Controls.Add(grid); AcceptButton=ok; CancelButton=cancel;
        void UpdateFields() { spacing.Enabled=Mode==2 || Mode==3; rotation.Enabled=scale.Enabled=seed.Enabled=Mode==4; }
        mode.SelectedIndexChanged+=(s,e)=>UpdateFields(); UpdateFields(); Game.Tool.StudioTheme.Apply(this);
    }
}
