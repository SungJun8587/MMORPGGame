using System;
using System.IO;
using System.Drawing;
using System.Collections.Generic;
using System.Windows.Forms;
using Game.MapCore;
using Game.Tool;
using OpenTK.Mathematics;

namespace Game.MapEditor;

internal sealed class LandscapeDiagnostics
{
    readonly LandscapeRegion region;
    readonly string folder;
    readonly string[] states;
    readonly string[] details;
    readonly LandscapeSeamAudit.Report report;
    int selected = -1;
    LandscapeDiagnostics(string folder)
    {
        this.folder = folder;
        region = LandscapeRegion.Load(folder);
        states = new string[region.Count]; details = new string[region.Count];
        for (int i = 0; i < region.Count; i++)
        {
            var b = region.Bounds(i);
            int w = (int)(b.Width * region.PixelsPerUnit), h = (int)(b.Height * region.PixelsPerUnit);
            string full = Check(region.ChunkPath(folder,i),w,h);
            string lod = Check(region.ChunkPath(Path.Combine(folder,"LOD"),i),(w+3)/4,(h+3)/4);
            states[i] = region.IsEmptyChunk(i) ? (full == "missing" && lod == "missing" ? "EMPTY" : "ERROR") :
                full == "OK" && lod == "OK" ? "READY" : full == "missing" && lod == "OK" ? "LOD" : "ERROR";
            details[i] = $"Full {w}x{h}: {full}; LOD {(w+3)/4}x{(h+3)/4}: {lod}";
        }
        report = LandscapeSeamAudit.Inspect(folder);
    }
    static string Check(string path,int w,int h)
    {
        if (!File.Exists(path)) return "missing";
        try { using var image = new Bitmap(path); return image.Width == w && image.Height == h ? "OK" : "size error"; }
        catch (Exception ex) { return ex.Message; }
    }
    public static LandscapeDiagnostics? Choose(string root)
    {
        using var dialog = new Form { Text="경관 청크 진단 (읽기 전용)", Width=600, Height=500, StartPosition=FormStartPosition.CenterScreen };
        var list = new ListBox { Dock=DockStyle.Fill };
        var ok = new Button { Text="검사 및 표시", Dock=DockStyle.Bottom, DialogResult=DialogResult.OK };
        var dirs = new List<string>();
        foreach (var layer in LandscapeCatalog.Load(root).Layers) { dirs.Add(LandscapeCatalog.DirectoryFor(root,layer)); list.Items.Add(layer.Folder); }
        dialog.Controls.Add(list); dialog.Controls.Add(ok); dialog.AcceptButton=ok;
        if (list.Items.Count>0) list.SelectedIndex=0;
        if (dialog.ShowDialog()!=DialogResult.OK || list.SelectedIndex<0) return null;
        return new LandscapeDiagnostics(dirs[list.SelectedIndex]);
    }
    public void Draw(Batch batch, Camera camera)
    {
        float px=1f/camera.Zoom;
        batch.Texture(0);
        for(int i=0;i<region.Count;i++)
        {
            var b=region.Bounds(i);
            Color4 c=states[i] switch { "READY"=>new Color4(.2f,.9f,.3f,.65f), "EMPTY"=>new Color4(.6f,.6f,.6f,.65f), "LOD"=>new Color4(1f,.7f,.1f,.8f), _=>new Color4(1f,.15f,.15f,.85f) };
            batch.Rect(b.X,b.Y,b.Width,b.Height,new Color4(c.R,c.G,c.B,.13f));
            batch.RectOutline(b.X,b.Y,b.Width,b.Height,2*px,c);
            if(i==selected) batch.RectOutline(b.X,b.Y,b.Width,b.Height,4*px,new Color4(1f,1f,.1f,1f));
        }
        foreach(var edge in report.Edges)
        {
            if(!edge.Review) continue;
            var b=region.Bounds(edge.First);
            bool full=edge.Level=="Full";
            var c=full?new Color4(1f,.1f,.1f,1f):new Color4(1f,.65f,.1f,1f);
            float offset=full?0:3*px;
            if(edge.Direction=="Right") batch.Rect(b.Right-offset-2*px,b.Y,2*px,b.Height,c);
            else batch.Rect(b.X,b.Bottom-offset-2*px,b.Width,2*px,c);
        }
    }
    public string Select(float x,float y)
    {
        selected=-1;
        for(int i=0;i<region.Count;i++) if(region.Bounds(i).Contains(x,y)) { selected=i; break; }
        if(selected<0) return "Outside diagnostic layer";
        return $"{Path.GetFileName(folder)} #{selected} {states[selected]} | {details[selected]}";
    }
    public void ShowDetails(Camera camera)
    {
        using var dialog=new Form { Text="청크 / 경계 검사 결과", Width=900, Height=600, StartPosition=FormStartPosition.CenterScreen };
        var list=new ListBox { Dock=DockStyle.Fill, HorizontalScrollbar=true };
        var indices=new List<int>();
        for(int i=0;i<region.Count;i++) { var b=region.Bounds(i); list.Items.Add($"#{i} {states[i]} ({b.X},{b.Y}) {details[i]}"); indices.Add(i); }
        foreach(var e in report.Edges) if(e.Review) { list.Items.Add($"{e.Level} #{e.First} -> #{e.Second} {e.Direction}: RGB {e.MeanColorJump:F1}, Alpha {e.MeanAlphaJump:F1}, jump {e.LargeJumpFraction:P0}"); indices.Add(e.First); }
        foreach(string error in report.Errors) { list.Items.Add(error); indices.Add(-1); }
        var focus=new Button { Dock=DockStyle.Bottom, Text="선택 청크로 이동", DialogResult=DialogResult.OK };
        dialog.Controls.Add(list); dialog.Controls.Add(focus); dialog.AcceptButton=focus;
        if(selected>=0) list.SelectedIndex=selected;
        if(dialog.ShowDialog()!=DialogResult.OK || list.SelectedIndex<0) return;
        int index=indices[list.SelectedIndex]; if(index<0)return;
        selected=index; var bounds=region.Bounds(index);
        camera.X=bounds.X+bounds.Width/2; camera.Y=bounds.Y+bounds.Height/2;
        camera.SetZoom(Math.Min(camera.Width/bounds.Width,camera.Height/bounds.Height)*.65f);
    }
}
