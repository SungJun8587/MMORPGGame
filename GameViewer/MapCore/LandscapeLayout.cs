using System;
using System.Drawing;
using System.IO;
namespace Game.MapCore;

// Shared authored landscape geometry; no GL or bitmap ownership.
public static class LandscapeLayout
{
    public const int X=180, Y=190, Width=140, Height=110, PixelsPerUnit=16, ChunkPixels=1024;
    public const int Columns=(Width*PixelsPerUnit+ChunkPixels-1)/ChunkPixels;
    public const int Rows=(Height*PixelsPerUnit+ChunkPixels-1)/ChunkPixels;
    public const int Count=Columns*Rows;
    public static bool Supports(MapFile map)=>map.ZoneId==1 && map.WorldWidth==500 && map.WorldHeight==500;
    public static RectangleF Bounds(int index)
    {
        if(index<0 || index>=Count) throw new ArgumentOutOfRangeException(nameof(index));
        int px=index%Columns*ChunkPixels, py=index/Columns*ChunkPixels;
        return new RectangleF(X+px/(float)PixelsPerUnit,Y+py/(float)PixelsPerUnit,
            Math.Min(ChunkPixels,Width*PixelsPerUnit-px)/(float)PixelsPerUnit,
            Math.Min(ChunkPixels,Height*PixelsPerUnit-py)/(float)PixelsPerUnit);
    }
    public static string ChunkPath(string directory,int index)
    {
        if(index<0 || index>=Count) throw new ArgumentOutOfRangeException(nameof(index));
        return Path.Combine(directory,$"{index/Columns:D3}_{index%Columns:D3}.png");
    }
    public static bool ValidSize(int index,int width,int height)
    { var b=Bounds(index); return width==b.Width*PixelsPerUnit && height==b.Height*PixelsPerUnit; }
}

// One authored ground region per zone; legacy files remain valid without a manifest.
public sealed class LandscapeRegion
{
    public int X { get; set; } = LandscapeLayout.X;
    public int Y { get; set; } = LandscapeLayout.Y;
    public int Width { get; set; } = LandscapeLayout.Width;
    public int Height { get; set; } = LandscapeLayout.Height;
    public int PixelsPerUnit { get; set; } = LandscapeLayout.PixelsPerUnit;
    public int[] EmptyChunks { get; set; } = Array.Empty<int>();
    public bool IsEmptyChunk(int index) => Array.IndexOf(EmptyChunks, index) >= 0;
    public int Columns => (Width*PixelsPerUnit+1023)/1024;
    public int Rows => (Height*PixelsPerUnit+1023)/1024;
    public int Count => Columns*Rows;
    public void Validate()
    {
        if(X<0 || Y<0 || Width<1 || Height<1 || Width>500 || Height>500 || X>500-Width || Y>500-Height || (PixelsPerUnit!=4 && PixelsPerUnit!=8 && PixelsPerUnit!=16))
            throw new InvalidDataException("Landscape region outside Zone1 or invalid resolution");
        if (EmptyChunks == null) throw new InvalidDataException("Null EmptyChunks");
        var seen = new System.Collections.Generic.HashSet<int>();
        foreach (int i in EmptyChunks)
            if (i < 0 || i >= Count || !seen.Add(i)) throw new InvalidDataException("Invalid EmptyChunks index");
    }
    public RectangleF Bounds(int i)
    {
        if(i<0 || i>=Count) throw new ArgumentOutOfRangeException(nameof(i));
        int px=i%Columns*1024, py=i/Columns*1024;
        return new RectangleF(X+px/(float)PixelsPerUnit,Y+py/(float)PixelsPerUnit,Math.Min(1024,Width*PixelsPerUnit-px)/(float)PixelsPerUnit,Math.Min(1024,Height*PixelsPerUnit-py)/(float)PixelsPerUnit);
    }
    public string ChunkPath(string dir,int i) => Path.Combine(dir,$"{i/Columns:D3}_{i%Columns:D3}.png");
    public bool ValidSize(int i,int w,int h) { var b=Bounds(i); return w==b.Width*PixelsPerUnit && h==b.Height*PixelsPerUnit; }
    public static LandscapeRegion Load(string dir)
    {
        var path=Path.Combine(dir,"Landscape.json");
        var region=File.Exists(path)?System.Text.Json.JsonSerializer.Deserialize<LandscapeRegion>(File.ReadAllText(path)) ?? throw new InvalidDataException("Empty landscape manifest"):new LandscapeRegion();
        region.Validate(); return region;
    }
    public void Save(string dir) { Validate(); File.WriteAllText(Path.Combine(dir,"Landscape.json"),System.Text.Json.JsonSerializer.Serialize(this,new System.Text.Json.JsonSerializerOptions{WriteIndented=true})); }
}

// Ordered ground and decorative overlays. Paths are restricted to direct child folders.
public sealed class LandscapeLayer
{
    public string Folder { get; set; } = "";
    public string Kind { get; set; } = "Ground";
    // Semantic role only: authored compositing order remains authoritative.
    public string Role { get; set; } = "Legacy";
    // Editor grouping only; does not change compositing order.
    public string Group { get; set; } = "General";
}
public sealed class LandscapeCatalog
{
    // Allow additional authored regions while retaining a bounded catalog.
    public const int MaxLayers = 128;
    public int Version { get; set; } = 1;
    public LandscapeLayer[] Layers { get; set; } = Array.Empty<LandscapeLayer>();
    public static LandscapeCatalog Load(string root)
    {
        string path=Path.Combine(root,"Layers.json");
        if(!File.Exists(path)) return new LandscapeCatalog { Layers=new[]{new LandscapeLayer()} };
        var c=System.Text.Json.JsonSerializer.Deserialize<LandscapeCatalog>(File.ReadAllText(path)) ?? throw new InvalidDataException("Empty layers");
        if(c.Version!=1 || c.Layers==null || c.Layers.Length>MaxLayers) throw new InvalidDataException("Invalid landscape catalog");
        var seen=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var l in c.Layers) {
            if(l==null || l.Folder==null || l.Folder.Length>64 || (l.Folder.Length!=0 && !System.Text.RegularExpressions.Regex.IsMatch(l.Folder,"^[a-zA-Z0-9_-]+$")) || !seen.Add(l.Folder) || (l.Kind!="Ground" && l.Kind!="Water" && l.Kind!="Decoration")) throw new InvalidDataException("Invalid landscape layer");
        }
        foreach (var l in c.Layers)
            if (l.Role != "Legacy" && l.Role != "Terrain" && l.Role != "Road" && l.Role != "Water" && l.Role != "Scenery" && l.Role != "Mixed")
                throw new InvalidDataException("Invalid landscape role");
        foreach (var l in c.Layers)
            if (string.IsNullOrEmpty(l.Group) || l.Group.Length > 64 || !System.Text.RegularExpressions.Regex.IsMatch(l.Group,"^[a-zA-Z0-9_-]+$"))
                throw new InvalidDataException("Invalid landscape group");
        return c;
    }
    public static string DirectoryFor(string root,LandscapeLayer layer)=>Path.Combine(root,layer.Folder);
}
