using System;
namespace Game.MapCore;

// Visual geometry only: collision export is deliberately independent.
public static class ObjectVisual
{
    public static bool HasBambooVariation(MapFile map, ObjectTemplate t, MapObject o, bool hq) =>
        map.ZoneId == 1 && hq && (o.Rotation == 0f || o.Rotation == 360f) &&
        (t.Sprite == "bamboo_a" || t.Sprite == "bamboo_b" || t.Sprite == "bamboo_c");
    public static void Size(MapFile map, ObjectTemplate t, MapObject o, bool hq, out float w, out float h)
    {
        w = t.Width * o.Scale; h = t.Height * o.Scale;
        if (!HasBambooVariation(map,t,o,hq)) return;
        float cluster = (float)(Math.Sin(o.X * .083 + o.Y * .051) * Math.Cos(o.Y * .117 - o.X * .029));
        float individual = (float)Math.Sin(o.X * 2.137 + o.Y * 3.719);
        w *= 1f + .13f * cluster + .07f * individual;
        h *= 1f + .10f * cluster - .06f * individual;
    }
    // Binary corner order: TL, TR, BL, BR. Flip changes UV, not geometry.
    public static void Corner(ObjectTemplate t, MapObject o, float w, float h, int i, out float x, out float y)
    {
        ColliderMath.Rotate(-t.PivotX*w + ((i&1)!=0?w:0f), -t.PivotY*h + ((i&2)!=0?h:0f), o.Rotation, out x,out y);
        x+=o.X; y+=o.Y;
    }
    public static bool Bounds(MapFile map, MapObject o, bool hq, out float x0,out float y0,out float x1,out float y1)
    {
        x0=y0=x1=y1=0;
        if (!map.Templates.TryGetValue(o.Template,out var t)) return false;
        Size(map,t,o,hq,out float w,out float h);
        Corner(t,o,w,h,0,out x0,out y0); x1=x0;y1=y0;
        for(int i=1;i<4;i++) { Corner(t,o,w,h,i,out float x,out float y); x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x);y1=Math.Max(y1,y); }
        return true;
    }
}
