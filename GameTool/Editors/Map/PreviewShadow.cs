using System;
using Game.MapCore;
using OpenTK.Mathematics;
namespace Game.MapEditor;
internal static class PreviewShadow
{
    private static void Ellipse(Batch b,float x,float y,float rx,float ry,float alpha)
    {
        if(rx<=0 || ry<=0) return;
        b.Texture(0);
        var c=new Color4(.13f,.17f,.12f,alpha);
        const int n=20;
        for(int i=0;i<n;i+=2)
        {
            float a=i*MathF.Tau/n, d=(i+1)*MathF.Tau/n, e=(i+2)*MathF.Tau/n;
            b.Quad(x,y,x+rx*MathF.Cos(a),y+ry*MathF.Sin(a),x+rx*MathF.Cos(d),y+ry*MathF.Sin(d),x+rx*MathF.Cos(e),y+ry*MathF.Sin(e),-1,-1,-1,-1,c);
        }
    }
    public static void Draw(Batch b,MapFile map,MapObject o,float minX,float minY,float maxX,float maxY)
    {
        if(!map.Templates.TryGetValue(o.Template,out var t)||ObjectShadow.NoShadow(t.Sprite)) return;
        ObjectVisual.Size(map,t,o,true,out float w,out float h);
        w=MathF.Abs(w); h=MathF.Abs(h);
        float pad=MathF.Max(w,h)*2;
        if(o.X+pad<minX||o.X-pad>maxX||o.Y+pad<minY||o.Y-pad>maxY) return;
        string s=t.Sprite;
        bool bamboo=s.StartsWith("bamboo_")||s.StartsWith("spring_bamboo_");
        bool tree=bamboo||s.StartsWith("tree_")||s.StartsWith("spring_tree_")||s.StartsWith("pine_");
        bool building=ObjectShadow.IsBuilding(s);
        float x=o.X,y=o.Y,rx=w*.25f,ry=rx*.44f;
        if(building)
        {
            ObjectVisual.Corner(t,o,w,h,2,out float ax,out float ay);
            ObjectVisual.Corner(t,o,w,h,3,out float bx,out float by);
            x=(ax+bx)*.5f;y=(ay+by)*.5f-h*.035f;
            rx=MathF.Max(w*.2f,MathF.Abs(bx-ax)*.46f);ry=MathF.Max(h*.065f,MathF.Abs(by-ay)*.32f);
        }
        if(tree||building)
        {
            float r=tree?w*(bamboo?.34f*.78f:.38f):rx;
            float v=tree?r*(bamboo?.36f:.49f):ry;
            float cast=MathF.Min(h*(bamboo?.4f:building?.34f:.30f),w*(building?.4f:.48f));
            for(int i=0;i<4;i++)
            {
                ObjectShadow.CastLayer(x,y,r,v,cast,i/3f,out float cx,out float cy,out float ex,out float ey);
                Ellipse(b,cx,cy,ex,ey,.05f);
            }
        }
        for(int i=0;i<3;i++) {float f=1f-i*.22f;Ellipse(b,x,y,rx*f,ry*f,.12f);}
    }
}
