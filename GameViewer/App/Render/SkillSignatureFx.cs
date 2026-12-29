using System;
using System.Drawing;
using GameViewer.Core.Data;
using GameViewer.Core.Logic;
using GameViewer.Core.World;

namespace GameViewer.App.Render
{
    // Cosmetic accents for server-confirmed skill release/impact, independent of damage and collision.
    // Keep the authored SkillFxTable palette and original range telegraph.
    internal sealed class SkillSignatureFx
    {
        private readonly Resources _res;
        private readonly PointF[] _shape = new PointF[4];
        private const float Tau = 6.283185307f;
        internal SkillSignatureFx(Resources res) { _res = res; }

        private static float Fade(float p) => 1f - AttackPose.EaseOut(Math.Clamp(p,0f,1f));
        private static bool Visible(ViewState v,float x,float y,float radius) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(radius) &&
            x+radius>=-12 && x-radius<=v.Width+12 && y+radius>=-12 && y-radius<=v.Height+12;
        private static Color Ink(int rgb,float alpha)
        {
            int a = ((int)Math.Clamp(alpha,0f,255f)) & ~15;
            return Color.FromArgb(a,(rgb>>16)&255,(rgb>>8)&255,rgb&255);
        }
        private Pen Pen(int rgb,float alpha,float width) => _res.Pen(Ink(rgb,alpha),Math.Clamp(MathF.Round(width*2f)*0.5f,1f,6f));
        private void Shard(IGfx g,float x,float y,float angle,float length,float width,int rgb,float alpha)
        {
            float ux=MathF.Cos(angle),uy=MathF.Sin(angle),nx=-uy,ny=ux;
            _shape[0]=new PointF(x+ux*length,y+uy*length);
            _shape[1]=new PointF(x+nx*width,y+ny*width);
            _shape[2]=new PointF(x-ux*length*0.45f,y-uy*length*0.45f);
            _shape[3]=new PointF(x-nx*width,y-ny*width);
            g.FillPolygon(_res.Brush(Ink(rgb,alpha)),_shape);
        }

        internal void Release(IGfx g,SkillFxInfo info,ViewEffect fx,ViewState v,long now)
        {
            if (fx.SkillSourceKind!=1 || info==null || info.Style==SkillFxStyle.Default) return;
            float p=fx.Progress(now);
            if (fx.Radius>0f)
            {
                bool self=info.Style==SkillFxStyle.Whirl || info.Style==SkillFxStyle.Roar || info.Style==SkillFxStyle.Nova;
                float x=self && fx.HasAttackOrigin ? fx.AttackOriginX : fx.X, y=self && fx.HasAttackOrigin ? fx.AttackOriginY : fx.Y;
                Ring(g,info,fx,v,p,v.ToScreenX(x),v.ToScreenY(y),fx.Radius); return;
            }
            if (info.Style==SkillFxStyle.Heal || info.Style==SkillFxStyle.Roar) return;
            if (!fx.HasAttackOrigin || p>=0.72f || v.Settings.Quality==GfxQuality.Low) return;
            float sx=v.ToScreenX(fx.AttackOriginX),sy=v.ToScreenY(fx.AttackOriginY)-v.Px(1.1f);
            float tx=v.ToScreenX(fx.X),ty=v.ToScreenY(fx.Y)-v.Px(1.1f);
            float dx=tx-sx,dy=ty-sy,dist=MathF.Sqrt(dx*dx+dy*dy);
            if (!float.IsFinite(dist) || dist<1f) return;
            float ux=dx/dist,uy=dy/dist,angle=MathF.Atan2(uy,ux);
            // Aimed skills use their authored range, not the cursor's arbitrary distance.
            float reach=fx.Value>0 ? Math.Min(v.Px(fx.Value/100f),dist) : Math.Min(dist,v.Px(3.8f));
            reach=Math.Clamp(reach,0f,180f);
            float alpha=210f*Fade(p/0.72f);
            float cx=sx+ux*reach*AttackPose.EaseOut(p*2.5f),cy=sy+uy*reach*AttackPose.EaseOut(p*2.5f);
            if (!Visible(v,cx,cy,180f)) return;
            int c1=info.Color1,c2=info.Color2;
            int chain=CombatVisualPolicy.ExtraAccents(fx.SkillChainDepth);
            switch(fx.SkillSourceTemplate)
            {
                case 1: // sword slash: nested tapered floating steel edges
                    if (info.Style!=SkillFxStyle.Blade && info.Style!=SkillFxStyle.Pierce) return;
                    for(int i=0;i<2+Math.Min(1,chain);++i)
                    {
                        float r=Math.Clamp(v.Px(1.15f+i*0.45f),4f,58f);
                        float sweep=65f+50f*AttackPose.EaseOut(p*2f);
                        g.DrawArc(Pen(i==0?c1:c2,alpha*(i==0?0.55f:1f),i==0?4f:1.5f),
                            cx-r,cy-r*0.74f,r*2f,r*1.48f,angle*57.29578f-100f+p*90f,sweep);
                    }
                    break;
                case 2: // archer: narrow directional feather chevrons, no extra arrows/hits
                    for(int i=0;i<3+Math.Min(1,chain);++i)
                    {
                        float back=Math.Min(reach*0.4f,(i+1)*v.Px(0.35f));
                        float x=cx-ux*back,y=cy-uy*back,sz=Math.Clamp(v.Px(0.23f),2f,12f);
                        g.DrawLine(Pen(c2,alpha*(1f-i*0.2f),1.5f),x-ux*sz-uy*sz,y-uy*sz+ux*sz,x+ux*sz,y+uy*sz);
                        g.DrawLine(Pen(c1,alpha*(1f-i*0.2f),1.5f),x-ux*sz+uy*sz,y-uy*sz-ux*sz,x+ux*sz,y+uy*sz);
                    }
                    break;
                case 3: // mage: non-ground orbital runes, preserves actual skill color
                    Orbit(g,v,cx,cy,Math.Clamp(v.Px(0.8f),4f,55f),p,c1,c2,alpha,4+chain);
                    break;
                case 4: // lance: twin tapered speed lines along the actual thrust axis
                    if (info.Style!=SkillFxStyle.Lance && info.Style!=SkillFxStyle.Pierce) return;
                    for(int i=-1;i<=1;i+=2)
                    {
                        float side=Math.Clamp(v.Px(0.26f),2f,12f)*i;
                        g.DrawLine(Pen(c1,alpha*0.65f,3f),sx-uy*side,sy+ux*side,cx-uy*side*0.25f,cy+ux*side*0.25f);
                    }
                    Shard(g,cx,cy,angle,Math.Clamp(v.Px(0.42f),3f,16f),Math.Clamp(v.Px(0.13f),1f,5f),c2,alpha);
                    // Additional axial marks stay on the actual release direction.
                    for(int i=0;i<chain;++i)
                    {
                        float d=Math.Min(reach*0.3f,v.Px(0.32f)*(i+1));
                        Shard(g,cx-ux*d,cy-uy*d,angle,Math.Clamp(v.Px(0.18f),2f,9f),1.5f,c1,alpha*0.55f);
                    }
                    break;
            }
        }

        private void Orbit(IGfx g,ViewState v,float x,float y,float r,float p,int c1,int c2,float alpha,int count)
        {
            for(int i=0;i<count;++i)
            {
                float a=i*Tau/count+p*3.5f;
                float px=x+MathF.Cos(a)*r,py=y+MathF.Sin(a)*r*0.58f;
                Shard(g,px,py,a+p,Math.Clamp(r*0.12f,2f,8f),Math.Clamp(r*0.05f,1f,3f),c2,alpha);
                g.DrawArc(Pen(c1,alpha*0.65f,1.5f),x-r,y-r*0.58f,r*2,r*1.16f,a*57.29578f-28f,24f);
            }
        }

        internal void Ring(IGfx g,SkillFxInfo info,ViewEffect fx,ViewState v,float p,float x,float y,float radius)
        {
            if (fx.SkillSourceKind!=1 || info==null || info.Style==SkillFxStyle.Default || radius<=0f ||
                p>=0.82f || v.Settings.Quality==GfxQuality.Low) return;
            float r=Math.Min(140f,v.Px(radius))* (0.38f+0.48f*AttackPose.EaseOut(p));
            if(r<4f || !Visible(v,x,y,r+30f)) return;
            int c1=info.Color1,c2=info.Color2;
            float a=175f*Fade(p/0.82f), cy=y-Math.Clamp(v.Px(0.75f),3f,36f);
            int chain=CombatVisualPolicy.ExtraAccents(fx.SkillChainDepth);
            if (info.Style==SkillFxStyle.Heal || info.Style==SkillFxStyle.Roar)
            { // supportive skill: gentle ascending motes rather than weapon marks
                for(int i=0;i<4;++i)
                {
                    float th=i*Tau/4+p*1.8f;
                    Shard(g,x+MathF.Cos(th)*r*0.7f,cy+MathF.Sin(th)*r*0.44f-v.Px(p*0.7f),-1.57f,5f,2f,c2,a);
                }
                return;
            }
            switch(fx.SkillSourceTemplate)
            {
                case 1:
                    for(int i=0;i<3;++i)
                        g.DrawArc(Pen(i%2==0?c1:c2,a,2f),x-r,cy-r*0.64f,r*2,r*1.28f,i*120f+p*270f,32f);
                    break;
                case 2:
                    // airborne arrow feathers confined to the skill's visual radius
                    for(int i=0;i<5;++i)
                    {
                        float th=i*Tau/5,rr=r*(0.5f+0.4f*AttackPose.EaseOut(p));
                        Shard(g,x+MathF.Cos(th)*rr,cy+MathF.Sin(th)*rr*0.6f-v.Px(0.7f*(1f-p)),1.15f,Math.Clamp(r*0.11f,3f,12f),2f,c2,a);
                    }
                    break;
                case 3: Orbit(g,v,x,cy,r,p,c1,c2,a,6+chain); break;
                case 4:
                    for(int i=0;i<4;++i)
                    {
                        float th=i*Tau/4+p*2.5f;
                        Shard(g,x+MathF.Cos(th)*r*0.72f,cy+MathF.Sin(th)*r*0.5f,th,Math.Clamp(r*0.20f,3f,18f),2.5f,c2,a);
                    }
                    break;
            }
        }

        internal void Projectile(IGfx g,SkillFxInfo info,ViewEffect fx,ViewState v,float t,float ex,float ey)
        {
            if(info==null || (info.Style!=SkillFxStyle.Arrow && info.Style!=SkillFxStyle.Fireball) ||
                (fx.SkillSourceKind!=1 && fx.SkillSourceKind!=3) || v.Settings.Quality==GfxQuality.Low || t>=1f) return;
            float x=v.ToScreenX(fx.X+(ex-fx.X)*t),y=v.ToScreenY(fx.Y+(ey-fx.Y)*t)-v.Px(1.4f);
            float angle=MathF.Atan2(v.ToScreenY(ey)-v.ToScreenY(fx.Y),v.ToScreenX(ex)-v.ToScreenX(fx.X));
            float r=Math.Clamp(v.Px(0.45f),3f,24f);
            if(!Visible(v,x,y,r*3f)) return;
            if(info.Style==SkillFxStyle.Arrow)
            {
                Shard(g,x-MathF.Cos(angle)*r*1.1f,y-MathF.Sin(angle)*r*1.1f,angle,r*0.8f,r*0.15f,info.Color2,160f);
            }
            else Orbit(g,v,x,y,r,t,info.Color1,info.Color2,145f,3+CombatVisualPolicy.ExtraAccents(fx.SkillChainDepth));
        }

        internal void Impact(IGfx g,SkillFxInfo info,ViewEffect fx,ViewState v,float p,float x,float y)
        {
            if(info==null || (info.Style!=SkillFxStyle.Arrow && info.Style!=SkillFxStyle.Fireball) ||
                (fx.SkillSourceKind!=1 && fx.SkillSourceKind!=3) || v.Settings.Quality==GfxQuality.Low || p>=0.55f) return;
            float r=Math.Clamp(v.Px(0.55f+0.9f*AttackPose.EaseOut(p*2f)),4f,60f);
            float cy=y-v.Px(1.1f);
            if(!Visible(v,x,cy,r*2f)) return;
            int n=(info.Style==SkillFxStyle.Arrow?4:6)+CombatVisualPolicy.ExtraAccents(fx.SkillChainDepth);
            for(int i=0;i<n;++i)
            {
                float th=i*Tau/n+p*0.6f;
                Shard(g,x+MathF.Cos(th)*r,cy+MathF.Sin(th)*r*0.7f,th,Math.Clamp(r*0.22f,2f,12f),2f,info.Color2,190f*Fade(p/0.55f));
            }
        }
    }
}
