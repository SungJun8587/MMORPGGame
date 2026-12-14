using System;
using System.Drawing;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

internal sealed class ObjectPropertiesDialog : Form
{
    public (float X,float Y,float Rotation,float Scale,bool Flip) Values { get; private set; }
    public ObjectPropertiesDialog(MapObject o, MapFile map)
    {
        Text = "Object properties — " + o.Template; ClientSize = new Size(420,300);
        StartPosition = FormStartPosition.CenterScreen; FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox=false; MinimizeBox=false;
        var grid=new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=2, RowCount=6, Padding=new Padding(12) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40)); grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
        for(int i=0;i<6;i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent,100f/6));
        NumericUpDown Field(string label,float value,float min,float max,int row)
        {
            var n=new NumericUpDown { DecimalPlaces=3, Minimum=(decimal)min, Maximum=(decimal)max, Increment=.1m, Dock=DockStyle.Fill };
            n.Value=(decimal)Math.Clamp(float.IsFinite(value)?value:min,min,max);
            grid.Controls.Add(new Label { Text=label, AutoSize=true, Anchor=AnchorStyles.Left },0,row); grid.Controls.Add(n,1,row); return n;
        }
        var x=Field("X",o.X,0,map.WorldWidth,0); var y=Field("Y",o.Y,0,map.WorldHeight,1);
        var r=Field("Rotation",((o.Rotation%360)+360)%360,0,360,2); var scale=Field("Scale",o.Scale,.1f,10,3);
        var flip=new CheckBox { Text="Horizontal flip",Checked=o.Flip,AutoSize=true }; grid.Controls.Add(flip,1,4);
        var ok=new Button { Text="Apply",Dock=DockStyle.Fill }; var cancel=new Button { Text="Cancel",Dock=DockStyle.Fill,DialogResult=DialogResult.Cancel };
        ok.Click+=(s,e)=> { Values=((float)x.Value,(float)y.Value,(float)r.Value%360,(float)scale.Value,flip.Checked); DialogResult=DialogResult.OK; };
        grid.Controls.Add(cancel,0,5);grid.Controls.Add(ok,1,5); Controls.Add(grid); AcceptButton=ok;CancelButton=cancel;
        Game.Tool.StudioTheme.Apply(this);
    }
}
