using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Drawing;
using System.Windows.Forms;
namespace Game.Tool;
internal sealed class NavigationReviewDialog : Form
{
    readonly TextBox output = new() { Multiline=true, ReadOnly=true, ScrollBars=ScrollBars.Both, Dock=DockStyle.Fill, WordWrap=false };
    public NavigationReviewDialog(string root, string mapPath)
    {
        Text="Collision / Navigation Review (read-only)"; Width=1000; Height=700;
        Controls.Add(output);
        var save=new Button { Text="Save report", Dock=DockStyle.Bottom, Height=36 };
        Controls.Add(save);
        save.Click += (_,_) => { using var d=new SaveFileDialog { Filter="Text|*.txt", FileName="navigation-review.txt" }; if(d.ShowDialog(this)==DialogResult.OK) try { File.WriteAllText(d.FileName,output.Text); } catch(Exception ex) { MessageBox.Show(this,ex.Message); } };
        StudioTheme.Apply(this);
        try { output.Text=Review(root,mapPath); } catch(Exception ex) { output.Text="Review failed: "+ex.Message; }
    }
    static string Review(string root,string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(path));
        var m=doc.RootElement;
        int w=m.GetProperty("Width").GetInt32(), h=m.GetProperty("Height").GetInt32(), zone=m.GetProperty("ZoneId").GetInt32();
        double size=m.GetProperty("TileSize").GetDouble();
        if(w<=0||h<=0||(long)w*h>2000000||!double.IsFinite(size)||size<=0) throw new InvalidDataException("Invalid map dimensions");
        int count=w*h;
        byte[] tiles=Convert.FromBase64String(m.GetProperty("Tiles").GetString()!);
        byte[] flags=Convert.FromBase64String(m.GetProperty("Blocked").GetString()!);
        if(tiles.Length!=count*2||flags.Length!=count) throw new InvalidDataException("Invalid tile or collision buffer length");
        var defs=new Dictionary<int,(bool blocked,bool water)>();
        foreach(var t in m.GetProperty("TileDefs").EnumerateArray())
            defs.Add(t.GetProperty("Id").GetInt32(),(t.GetProperty("Blocked").GetBoolean(),t.GetProperty("Name").GetString()=="water"));
        var blocked=new bool[count]; int water=0, waterOpen=0, unknown=0;
        for(int i=0;i<count;i++) {
            int id=tiles[i*2]|tiles[i*2+1]<<8;
            if(!defs.TryGetValue(id,out var def)) { unknown++; blocked[i]=true; continue; }
            blocked[i]=flags[i]!=0||def.blocked;
            if(def.water) { water++; if(flags[i]==0) waterOpen++; }
        }
        var lines=new List<string> { $"Zone {zone}: {w} x {h}, tile size {size}", $"Blocked cells: {blocked.Count(x=>x)}", $"Water cells: {water}; water without explicit block flag: {waterOpen}", $"Unknown tile IDs: {unknown}", "BFS: four-neighbor tile approximation; excludes object and server geometry." };
        var visited=new bool[count]; var queue=new Queue<int>(); var components=new List<int>();
        for(int i=0;i<count;i++) {
            if(blocked[i]||visited[i]) continue;
            visited[i]=true; queue.Enqueue(i); int cells=0;
            while(queue.Count>0) {
                int a=queue.Dequeue(); cells++; int x=a%w,y=a/w;
                void Visit(int b) { if(!blocked[b]&&!visited[b]) { visited[b]=true; queue.Enqueue(b); } }
                if(x>0) Visit(a-1); if(x+1<w) Visit(a+1); if(y>0) Visit(a-w); if(y+1<h) Visit(a+w);
            }
            components.Add(cells);
        }
        lines.Add($"Walkable components: {components.Count}; largest: {components.DefaultIfEmpty(0).Max()}");
        lines.Add("Component sizes (top 20): "+string.Join(", ",components.OrderByDescending(x=>x).Take(20)));
        var blockFile=Path.Combine(root,"Block.json");
        var shapes=File.Exists(blockFile)?Game.MapEditor.CollisionReview.Load(blockFile,checked((uint)zone)):null;
        Game.ZoneCore.BlockMap? serverMap=null;
        if(shapes != null)
        {
            double worldW=w*size, worldH=h*size;
            if(worldW<=2000000 && worldH<=2000000 && Math.Ceiling(worldW)*Math.Ceiling(worldH)<=2000000)
            {
                int pw=(int)Math.Ceiling(worldW), ph=(int)Math.Ceiling(worldH);
                var solid=new bool[pw*ph];
                for(int py=0;py<ph;py++) for(int px=0;px<pw;px++)
                {
                    double x=Math.Min(px+0.5,worldW-1e-9), y=Math.Min(py+0.5,worldH-1e-9);
                    solid[py*pw+px]=blocked[(int)(y/size)*w+(int)(x/size)];
                }
                if(!Game.ZoneCore.BlockMapFile.Load(blockFile,checked((uint)zone),0,0,(float)worldW,(float)worldH,Game.ZoneCore.BlockMap.DefaultCellSize,out serverMap))
                    throw new InvalidDataException("Server BlockMapFile.Load failed; see server loader log.");
                if(serverMap!=null)
                {
                    if(serverMap.CellsX!=pw||serverMap.CellsY!=ph) throw new InvalidDataException("Server grid dimensions differ");
                    for(int py=0;py<ph;py++) for(int px=0;px<pw;px++)
                        solid[py*pw+px] |= serverMap.IsCellBlocked(px,py);
                }
                int regions=0, largest=0, blockedCount=solid.Count(v=>v);
                var q=new Queue<int>();
                for(int i=0;i<solid.Length;i++)
                {
                    if(solid[i]) continue;
                    regions++; int cells=0; solid[i]=true; q.Enqueue(i);
                    while(q.Count>0)
                    {
                        int a=q.Dequeue(); cells++;
                        void Visit(int b) { if(!solid[b]) { solid[b]=true; q.Enqueue(b); } }
                        if(a%pw>0) Visit(a-1); if(a%pw+1<pw) Visit(a+1);
                        if(a/pw>0) Visit(a-pw); if(a/pw+1<ph) Visit(a+pw);
                    }
                    largest=Math.Max(largest,cells);
                }
                lines.Add($"1-unit review: {pw} x {ph}; blocked: {blockedCount}; regions: {regions}; largest: {largest}; server BlockMap rasterization + tile flags");
            }
            else lines.Add("1-unit review skipped: 2,000,000 cell safety limit.");
        }
        else lines.Add("1-unit review unavailable: Block.json missing.");
        foreach(string name in new[]{"Block","Npc","Spawn"}) {
            string file=Path.Combine(root,name+".json");
            if(!File.Exists(file)) { lines.Add("Missing: "+file); continue; }
            using var rows=JsonDocument.Parse(File.ReadAllText(file));
            int total=0, invalid=0, onBlocked=0, onGeometry=0;
            foreach(var row in rows.RootElement.GetProperty(name).EnumerateArray()) {
                if(row.GetProperty("ZoneId").GetInt32()!=zone) continue;
                total++; double x=row.GetProperty("X").GetDouble(), y=row.GetProperty("Y").GetDouble();
                if(!double.IsFinite(x)||!double.IsFinite(y)||x<0||y<0||x>=w*size||y>=h*size) { invalid++; continue; }
                if(name=="Block") {
                    string? type=row.GetProperty("Type").GetString();
                    bool Positive(string key)=>row.TryGetProperty(key,out var v)&&v.TryGetDouble(out double n)&&double.IsFinite(n)&&n>0;
                    if(!(type=="Circle"?Positive("R"):type=="Rect"&&Positive("W")&&Positive("H"))) invalid++;
                } else {
                    if(blocked[(int)(y/size)*w+(int)(x/size)]) onBlocked++;
                    if(serverMap!=null && serverMap.IsCellBlocked((int)x,(int)y)) onGeometry++;
                }
            }
            lines.Add($"{name}: {total}, invalid geometry/coordinates: {invalid}, on blocked tile: {onBlocked}; on Block.json geometry: {(shapes==null || (serverMap==null && shapes.Count>0)?"unverified":onGeometry.ToString())}");
        }
        lines.Add("Read-only diagnostic. No runtime verification or deployment approval.");
        return string.Join(Environment.NewLine,lines);
    }
}
