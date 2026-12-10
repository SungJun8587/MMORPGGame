using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json;
namespace Game.Tool;
internal static class AtlasRepack
{
    // Staging only: never modify the live atlas pair.
    public static void Build(string maps, string key, string png, string output)
    {
        const int side=4096, pad=2;
        if(string.IsNullOrWhiteSpace(key)||key.Length>128||key.Any(c=>!char.IsLetterOrDigit(c)&&c!='_'&&c!='-')) throw new InvalidDataException("Invalid Sprite ID");
        var doc=JsonNode.Parse(File.ReadAllText(Path.Combine(maps,"Atlas.json")))!.AsObject();
        if(doc["Image"]?.GetValue<string>()!="Atlas.png") throw new InvalidDataException("Only single-page Atlas.png is supported");
        var sprites=doc["Sprites"]!.AsObject();
        using var old=new Bitmap(Path.Combine(maps,"Atlas.png"));
        using var replacement=new Bitmap(png);
        var groups=new Dictionary<Rectangle,List<string>>();
        foreach(var pair in sprites) {
            var v=pair.Value!; var r=new Rectangle(v["X"]!.GetValue<int>(),v["Y"]!.GetValue<int>(),v["W"]!.GetValue<int>(),v["H"]!.GetValue<int>());
            if(r.X<0||r.Y<0||r.Width<=0||r.Height<=0||(long)r.X+r.Width>old.Width||(long)r.Y+r.Height>old.Height) throw new InvalidDataException("Invalid rectangle: "+pair.Key);
            if(pair.Key==key) continue;
            if(!groups.TryGetValue(r,out var names)) groups[r]=names=new List<string>(); names.Add(pair.Key);
        }
        var items=groups.Select(g=>(Source:old,Rect:g.Key,Names:g.Value)).ToList();
        items.Add((replacement,new Rectangle(0,0,replacement.Width,replacement.Height),new List<string>{key}));
        var placements=new List<(Bitmap Source,Rectangle Rect,List<string> Names,Rectangle Dest)>();
        int x=0,y=0,row=0;
        foreach(var item in items.OrderByDescending(i=>i.Rect.Height).ThenByDescending(i=>i.Rect.Width)) {
            int w=checked(item.Rect.Width+2*pad),h=checked(item.Rect.Height+2*pad);
            if(w>side||h>side) throw new InvalidDataException("Sprite exceeds atlas limit");
            if(x+w>side){x=0;y+=row;row=0;}
            if(y+h>side) throw new InvalidDataException("Atlas exceeds 4096x4096; no files written");
            placements.Add((item.Source,item.Rect,item.Names,new Rectangle(x+pad,y+pad,item.Rect.Width,item.Rect.Height))); x+=w;row=Math.Max(row,h);
        }
        using var atlas=new Bitmap(side,y+row,PixelFormat.Format32bppArgb);
        using(var g=Graphics.FromImage(atlas)) {
            g.CompositingMode=CompositingMode.SourceCopy; g.InterpolationMode=InterpolationMode.NearestNeighbor; g.PixelOffsetMode=PixelOffsetMode.Half;
            foreach(var p in placements) {
                g.DrawImage(p.Source,p.Dest,p.Rect,GraphicsUnit.Pixel);
                foreach(string name in p.Names) {
                    var v=sprites[name] as JsonObject; if(v==null) {v=new JsonObject();sprites[name]=v;}
                    v["X"]=p.Dest.X;v["Y"]=p.Dest.Y;v["W"]=p.Dest.Width;v["H"]=p.Dest.Height;
                }
            }
        }
        output=Path.GetFullPath(output); maps=Path.GetFullPath(maps);
        if(string.Equals(output.TrimEnd(Path.DirectorySeparatorChar),maps.TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase)) throw new IOException("Choose a separate staging folder");
        Directory.CreateDirectory(output);
        string dest=Path.Combine(output,"Atlas.png"), json=Path.Combine(output,"Atlas.json");
        if(File.Exists(dest)||File.Exists(json)) throw new IOException("Output atlas already exists");
        string temp=Path.Combine(output,".atlas-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
        bool moved=false;
        try {
            string a=Path.Combine(temp,"Atlas.png"),b=Path.Combine(temp,"Atlas.json");
            atlas.Save(a,ImageFormat.Png); File.WriteAllText(b,doc.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
            using(var check=new Bitmap(a)) {if(check.Size!=atlas.Size) throw new InvalidDataException("PNG verification failed");}
            File.Move(a,dest); moved=true; File.Move(b,json);
        } catch {if(moved) File.Delete(dest);throw;} finally {Directory.Delete(temp,true);}
    }
}
