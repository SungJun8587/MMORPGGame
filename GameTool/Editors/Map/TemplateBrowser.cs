using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

internal sealed class TemplateBrowser : Form
{
    readonly List<Bitmap> pages = new();
    readonly AtlasFile? atlas;
    public string? SelectedName { get; private set; }
    public TemplateBrowser(MapFile map, IReadOnlyList<string> names, string? atlasPath)
    {
        Text="Object thumbnail browser"; Size=new Size(850,650); MinimumSize=new Size(550,400); StartPosition=FormStartPosition.CenterScreen;
        if(atlasPath!=null) try {
            atlas=AtlasFile.Load(atlasPath,out _);
            if(atlas!=null) foreach(var file in new[]{atlas.Image}.Concat(atlas.AdditionalImages)) {
                using var image=new Bitmap(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(atlasPath))!,file)); pages.Add(new Bitmap(image));
            }
        } catch { foreach(var p in pages)p.Dispose();pages.Clear(); }
        var search=new TextBox { Dock=DockStyle.Top,PlaceholderText="Template or sprite name" };
        var list=new ListBox { Dock=DockStyle.Fill,DrawMode=DrawMode.OwnerDrawFixed,ItemHeight=76,IntegralHeight=false };
        var status=new Label { Dock=DockStyle.Bottom,Height=28 };
        var ok=new Button { Text="Place selected template",Dock=DockStyle.Bottom,Height=38 };
        void Filter(){list.BeginUpdate();try {list.Items.Clear();foreach(var n in names)if(n.Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)||map.Templates[n].Sprite.Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase))list.Items.Add(n);if(list.Items.Count>0)list.SelectedIndex=0;}finally{list.EndUpdate();}status.Text=$"{list.Items.Count} / {names.Count} templates";ok.Enabled=list.SelectedIndex>=0;}
        void Choose(){if(list.SelectedItem is string n){SelectedName=n;DialogResult=DialogResult.OK;}}
        list.DrawItem+=(s,e)=>{
            if(e.Index<0)return; e.DrawBackground(); var n=(string)list.Items[e.Index];var t=map.Templates[n];
            var area=new Rectangle(e.Bounds.X+5,e.Bounds.Y+5,64,64); e.Graphics.FillRectangle(Brushes.DimGray,area);
            if(atlas!=null && atlas.Sprites.TryGetValue(t.Sprite,out var a)&&a.Page>=0&&a.Page<pages.Count&&a.W>0&&a.H>0){
                var p=pages[a.Page]; if(a.X>=0&&a.Y>=0&&(long)a.X+a.W<=p.Width&&(long)a.Y+a.H<=p.Height){float z=Math.Min(64f/a.W,64f/a.H);float w=a.W*z,h=a.H*z;e.Graphics.DrawImage(p,new RectangleF(area.X+(64-w)/2,area.Y+(64-h)/2,w,h),new RectangleF(a.X,a.Y,a.W,a.H),GraphicsUnit.Pixel);}
            }
            TextRenderer.DrawText(e.Graphics,n,e.Font,new Rectangle(area.Right+10,e.Bounds.Y+8,Math.Max(1,e.Bounds.Width-85),25),e.ForeColor,TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(e.Graphics,$"{t.Sprite} | {t.Width:0.##} × {t.Height:0.##}",e.Font,new Rectangle(area.Right+10,e.Bounds.Y+35,Math.Max(1,e.Bounds.Width-85),25),e.ForeColor,TextFormatFlags.EndEllipsis);e.DrawFocusRectangle();
        };
        search.TextChanged+=(s,e)=>Filter();list.SelectedIndexChanged+=(s,e)=>ok.Enabled=list.SelectedIndex>=0;list.DoubleClick+=(s,e)=>Choose();ok.Click+=(s,e)=>Choose();
        Controls.Add(list);Controls.Add(search);Controls.Add(status);Controls.Add(ok);AcceptButton=ok;Game.Tool.StudioTheme.Apply(this);Filter();
    }
    protected override void Dispose(bool disposing){if(disposing){foreach(var p in pages)p.Dispose();pages.Clear();}base.Dispose(disposing);}
}
