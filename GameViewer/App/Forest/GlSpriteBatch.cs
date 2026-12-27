using System;
using System.Drawing;
using System.Runtime.InteropServices;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    // Current GL context required. Caller owns textures and blend/depth/scissor state.
    // Premultiplied alpha; UV origin is the first uploaded texture row.
    internal sealed class GlSpriteBatch : IDisposable
    {
        private const int Stride = 7, Capacity = 2048 * 6;
        private readonly float[] _data = GC.AllocateUninitializedArray<float>(Capacity * Stride, pinned: true);
        private uint _program, _actorProgram, _vao, _vbo, _texture;
        private int _count, _width, _height, _screen, _sampler, _actorCellLoc, _actorTintLoc, _actorScreen, _actorSampler;
        private int _actorCell;
        private float _actorR = 1f, _actorG = 1f, _actorB = 1f;
        private bool _active;
        public int DrawCalls { get; private set; }
        public int SpriteCount { get; private set; }
        public int TextureBinds { get; private set; }
        private const string Vs = @"#version 330 core
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aUv;
layout(location=2) in float aAlpha;
layout(location=3) in vec2 aWind;
uniform vec2 uScreen;
out vec2 vUv;
out float vAlpha;
void main(){ vec2 p=aPos+vec2(aWind.x*aWind.y,0.0); vec2 n=p/uScreen*2.0-1.0;
 gl_Position=vec4(n.x,-n.y,0.0,1.0); vUv=aUv; vAlpha=aAlpha; }";
        private const string Fs = @"#version 330 core
uniform sampler2D uTex;
in vec2 vUv;
in float vAlpha;
out vec4 oColor;
void main(){ oColor=texture(uTex,vUv)*vAlpha; }";
        private const string ActorFs = @"#version 330 core
uniform sampler2D uTex;
in vec2 vUv;
in float vAlpha;
out vec4 oColor;
uniform int uActorCell;
uniform vec3 uActorTint;
vec4 actorTap(ivec2 p){
    if(any(lessThan(p,ivec2(0))) || any(greaterThanEqual(p,ivec2(uActorCell)))) return vec4(0.0);
    vec4 c=texelFetch(uTex,p,0);
    return vec4(min(c.rgb*uActorTint,vec3(c.a)),c.a);
}
void main(){
    // Exact source rectangle: never filter into stale resolve pixels outside cell.
    vec2 p=vUv*vec2(textureSize(uTex,0))-vec2(0.5);
    ivec2 i=ivec2(floor(p)); vec2 f=fract(p);
    oColor=mix(mix(actorTap(i),actorTap(i+ivec2(1,0)),f.x),
               mix(actorTap(i+ivec2(0,1)),actorTap(i+ivec2(1,1)),f.x),f.y)*vAlpha;
}";
        public GlSpriteBatch()
        {
            try {
                _program=ZoneGl.LinkProgram(Vs,Fs,"sprite batch");
                _screen=Gl.GetUniformLocation(_program,"uScreen");
                _sampler=Gl.GetUniformLocation(_program,"uTex");
                _vao=Gl.GenVao(); _vbo=Gl.GenBuffer();
                Gl.BindVertexArray(_vao); Gl.BindBuffer(Gl.ARRAY_BUFFER,_vbo);
                int offset=0;
                for(uint i=0;i<4;i++) { int size=i==2?1:2; Gl.EnableVertexAttribArray(i); Gl.VertexAttribPointer(i,size,Gl.FLOAT,0,Stride*4,(IntPtr)(offset*4)); offset+=size; }
                Gl.BindVertexArray(0);
            } catch { Dispose(); throw; }
        }
        public void Begin(int width,int height)
        {
            if(_program==0) throw new ObjectDisposedException(nameof(GlSpriteBatch));
            if(_active) throw new InvalidOperationException("Batch already active");
            if(width<=0 || height<=0) throw new ArgumentOutOfRangeException(nameof(width));
            _width=width; _height=height; _count=0; _texture=0; _actorCell=0; _active=true;
            DrawCalls=SpriteCount=TextureBinds=0;
        }
        // Caller supplies sorted sprites; no texture sorting (preserves painter order).
        public void Add(uint texture, RectangleF dest, RectangleF uv, float alpha=1f,
            float radians=0f, float pivotX=0.5f, float pivotY=1f, bool flip=false, float windPixels=0f)
        {
            if(!_active) throw new InvalidOperationException("Begin required");
            if(texture==0 || dest.Width<=0 || dest.Height<=0 || alpha<=0) return;
            if(_count+6>Capacity || (_count>0 && _texture!=texture)) Flush();
            _texture=texture;
            float c=radians==0f ? 1f : MathF.Cos(radians), s=radians==0f ? 0f : MathF.Sin(radians);
            float opacity=Math.Clamp(alpha,0f,1f);
            for(int k=0;k<6;k++) {
                int corner=k==0?0:k==1?1:k==2||k==3?2:k==4?1:3;
                float x=corner&1,y=corner>>1;
                float dx=(x-pivotX)*dest.Width,dy=(y-pivotY)*dest.Height;
                int i=_count++*Stride;
                _data[i++]=dest.X+pivotX*dest.Width+dx*c-dy*s;
                _data[i++]=dest.Y+pivotY*dest.Height+dx*s+dy*c;
                _data[i++]=uv.X+(flip?1-x:x)*uv.Width; _data[i++]=uv.Y+y*uv.Height;
                _data[i++]=opacity; _data[i++]=windPixels; _data[i++]=1-y;
            }
            SpriteCount++;
        }
        // Single borrowed actor transaction; normal sprites always use neutral sampling.
        internal void DrawActor(uint texture, RectangleF dest, RectangleF uv, int cell, float r, float g, float b)
        {
            Flush();
            if (_actorProgram == 0)
            {
                _actorProgram=ZoneGl.LinkProgram(Vs,ActorFs,"shared actor sprite");
                _actorScreen=Gl.GetUniformLocation(_actorProgram,"uScreen");
                _actorSampler=Gl.GetUniformLocation(_actorProgram,"uTex");
                _actorCellLoc=Gl.GetUniformLocation(_actorProgram,"uActorCell");
                _actorTintLoc=Gl.GetUniformLocation(_actorProgram,"uActorTint");
            }
            _actorCell=cell; _actorR=r; _actorG=g; _actorB=b;
            try { Add(texture,dest,uv); Flush(); }
            finally { _actorCell=0; _actorR=_actorG=_actorB=1f; }
        }
        // Flush before external GL draws or state changes. GL bindings are intentionally not restored.
        public void Flush()
        {
            if(_count==0) return;
            if (_actorCell != 0)
            {
                Gl.UseProgram(_actorProgram); Gl.Uniform2f(_actorScreen,_width,_height); Gl.Uniform1i(_actorSampler,0);
                Gl.Uniform1i(_actorCellLoc,_actorCell); Gl.Uniform3f(_actorTintLoc,_actorR,_actorG,_actorB);
            }
            else { Gl.UseProgram(_program); Gl.Uniform2f(_screen,_width,_height); Gl.Uniform1i(_sampler,0); }
            Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D,_texture); TextureBinds++;
            Gl.BindVertexArray(_vao); Gl.BindBuffer(Gl.ARRAY_BUFFER,_vbo);
            Gl.BufferData(Gl.ARRAY_BUFFER,(IntPtr)(_count*Stride*4),Marshal.UnsafeAddrOfPinnedArrayElement(_data,0),0x88E0u);
            Gl.DrawArrays(Gl.TRIANGLES,0,_count); DrawCalls++; _count=0;
        }
        public void End(){ if(!_active) return; Flush(); _active=false; }
        public void Dispose(){ if(_actorProgram!=0){Gl.DeleteProgram(_actorProgram);_actorProgram=0;} _active=false; _count=0; Gl.DeleteBuf(_vbo); _vbo=0; Gl.DeleteVao(_vao); _vao=0; if(_program!=0){Gl.DeleteProgram(_program);_program=0;} }
    }
}
