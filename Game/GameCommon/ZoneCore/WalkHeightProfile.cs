using System;
using System.IO;
using System.Text.Json;

namespace Game.Terrain
{
    // Immutable validated profile. Load once, sample without allocations.
    internal sealed class WalkHeightProfile
    {
        private readonly float minX, maxX, minY, maxY, edgeWidth, rampWidth, height;
        private readonly float[]? vertices;
        private readonly int columns;
        internal bool Enabled { get; }
        internal float MaxHeight => Enabled ? height : 0f;
        private WalkHeightProfile(bool enabled, float[] p, float[]? grid = null)
        {
            Enabled = enabled;
            vertices = grid;
            columns = (int)((p[1]-p[0])/2)+1;
            minX=p[0]; maxX=p[1]; minY=p[2]; maxY=p[3];
            edgeWidth=p[4]; rampWidth=p[5]; height=p[6];
        }
        internal static WalkHeightProfile Parse(JsonElement root, uint zoneId)
        {
            int version = root.GetProperty("Version").GetInt32();
            if (zoneId == 0 || (version!=3 && version!=4 && version!=5) ||
                root.GetProperty("ZoneId").GetUInt32()!=zoneId)
                throw new InvalidDataException("Invalid walk profile version or zone.");
            var profile=root.GetProperty("Profile");
            if(profile.GetProperty("Kind").GetString()!=(version==3 ? "Ramp" : version==4 ? "VertexGrid" : "ShoreVertexGrid"))
                throw new InvalidDataException("Unsupported walk profile kind.");
            string[] names={"MinX","MaxX","MinY","MaxY","EdgeWidth","RampWidth","Height"};
            var p=new float[names.Length];
            for(int i=0;i<p.Length;i++)
            {
                p[i]=profile.GetProperty(names[i]).GetSingle();
                if(!float.IsFinite(p[i]) || Math.Abs(p[i])>1000000f)
                    throw new InvalidDataException("Invalid walk profile number.");
            }
            if(p[1]<=p[0] || p[3]<=p[2] || p[4]<=0 || p[5]<=0 ||
                p[4]>(p[1]-p[0])/2 || p[5]>(p[3]-p[2])/2 || p[6]<0 || p[6]>100f)
                throw new InvalidDataException("Invalid walk profile dimensions.");
            // Version 3 uses the existing 2-world-unit tile grid. Require exact coverage.
            for(int i=0;i<4;i++) if(p[i]<0 || p[i]%2!=0)
                throw new InvalidDataException("Profile bounds must align to tile grid.");
            var cells=root.GetProperty("Cells");
            double count=((double)p[1]-p[0])/2*((double)p[3]-p[2])/2;
            if(count>4096 || cells.GetArrayLength()!=count)
                throw new InvalidDataException("Invalid profile cell count.");
            var seen=new System.Collections.Generic.HashSet<(int,int)>();
            foreach(var cell in cells.EnumerateArray())
            {
                int x=cell.GetProperty("X").GetInt32(), y=cell.GetProperty("Y").GetInt32();
                if(x<p[0]/2 || x>=p[1]/2 || y<p[2]/2 || y>=p[3]/2 ||
                    !seen.Add((x,y)) || string.IsNullOrWhiteSpace(cell.GetProperty("Sprite").GetString()))
                    throw new InvalidDataException("Invalid or duplicate profile cell.");
            }
            // V5 is restricted to the audited Zone1 north shore. Other boundaries remain zero.
            if(version==5 && (zoneId!=1 || p[0]!=424 || p[1]!=436 || p[2]!=174 || p[3]!=198 || p[6]!=8))
                throw new InvalidDataException("Unsupported shore profile bounds.");
            float[]? grid = null;
            if(version>=4)
            {
                int cols=(int)((p[1]-p[0])/2)+1, rows=(int)((p[3]-p[2])/2)+1;
                var values=profile.GetProperty("Vertices");
                if(values.GetArrayLength()!=cols*rows) throw new InvalidDataException("Invalid vertex count.");
                grid=new float[cols*rows]; int i=0;
                foreach(var value in values.EnumerateArray())
                {
                    float h=value.GetSingle(); int x=i%cols,y=i/cols;
                    if(!float.IsFinite(h) || h<0 || h>p[6] ||
                        ((x==0 || y==0 || x==cols-1 || (y==rows-1 && version!=5)) && h!=0))
                        throw new InvalidDataException("Invalid vertex height or boundary.");
                    grid[i++]=h;
                }
                for(int y=0;y<rows-1;y++) for(int x=0;x<cols-1;x++)
                {
                    int k=y*cols+x;
                    double dx=Math.Max(Math.Abs(grid[k+1]-grid[k]),Math.Abs(grid[k+cols+1]-grid[k+cols]))/2;
                    double dy=Math.Max(Math.Abs(grid[k+cols]-grid[k]),Math.Abs(grid[k+cols+1]-grid[k+1]))/2;
                    if(dx*dx+dy*dy>6.25) throw new InvalidDataException("Vertex grid exceeds slope limit.");
                }
            }
            return new WalkHeightProfile(root.GetProperty("Enabled").GetBoolean(),p,grid);
        }
        // Conservative bounding-box rejection: touching the zero-height boundary is safe.
        internal bool MayIntersect(float x0, float y0, float x1, float y1)
        {
            return Enabled && height > 0f && Math.Max(x0,x1)>minX &&
                Math.Min(x0,x1)<maxX && Math.Max(y0,y1)>minY && Math.Min(y0,y1)<=maxY;
        }
        // A nonzero open shore edge is a discontinuity, not a walkable ramp.
        internal bool CrossesRaisedShore(float x0, float y0, float x1, float y1)
        {
            if (!Enabled || vertices == null || (y0 > maxY) == (y1 > maxY))
                return false;
            double t = ((double)maxY - y0) / ((double)y1 - y0);
            double x = x0 + ((double)x1 - x0) * t;
            return x > minX && x < maxX && Sample((float)x, maxY) > 0f;
        }
        internal float Sample(float x,float y)
        {
            if(!Enabled || !float.IsFinite(x) || !float.IsFinite(y) ||
                x<=minX || x>=maxX || y<=minY || y>maxY) return 0f;
            if(vertices!=null)
            {
                float gx=(x-minX)/2, gy=(y-minY)/2;
                int ix=Math.Min(columns-2,(int)gx), iy=Math.Min(vertices.Length/columns-2,(int)gy);
                float u=gx-ix,v=gy-iy; int k=iy*columns+ix;
                float a=vertices[k]+(vertices[k+1]-vertices[k])*u;
                float b=vertices[k+columns]+(vertices[k+columns+1]-vertices[k+columns])*u;
                return a+(b-a)*v;
            }
            float edge=Math.Min(1f,Math.Min(x-minX,maxX-x)/edgeWidth);
            float ramp=Math.Min(1f,Math.Min(y-minY,maxY-y)/rampWidth);
            return height*edge*ramp;
        }
        internal static JsonDocument Read(string path)
        {
            using var stream=File.OpenRead(path);
            if(stream.Length>65536) throw new InvalidDataException("Walk profile too large.");
            return JsonDocument.Parse(stream);
        }
    }
}
