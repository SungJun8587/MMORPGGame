using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Core.Gfx;
using GameViewer.App.Render;

namespace GameViewer.App.Forest
{
    // One ordered screen-space draw, premultiplied alpha, no per-particle texture.
    // Called only inside a ZoneGl composition transaction, on the owning GL context.
    internal sealed class CombatParticleBatch : IDisposable
    {
        internal const int MaxParticles = GameViewer.Core.Logic.CombatVisualPolicy.ParticleBatchCapacity;
        private const int Stride = 9;
        private readonly float[] _vertices = GC.AllocateUninitializedArray<float>(MaxParticles * 6 * Stride, pinned: true);
        private uint _program, _vao, _vbo;
        private int _screen;
        private const string Vs = @"#version 330 core
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aLocal;
layout(location=2) in vec4 aColor;
layout(location=3) in float aShape;
uniform vec2 uScreen;
out vec2 vLocal;
out vec4 vColor;
flat out float vShape;
void main(){ vec2 p=aPos/uScreen*2.0-1.0; gl_Position=vec4(p.x,-p.y,0.0,1.0);
vLocal=aLocal; vColor=aColor; vShape=aShape; }";
        private const string Fs = @"#version 330 core
in vec2 vLocal;
in vec4 vColor;
flat in float vShape;
out vec4 oColor;
void main(){ float d=length(vLocal); float aa=max(fwidth(d),0.0001);
// The cached 64px glow has a 31px radius and transparent 1px border.
float coverage=vShape>0.5 ? clamp(1.0-d*(32.0/31.0),0.0,1.0) : 1.0-smoothstep(1.0-aa*0.5,1.0+aa*0.5,d);
oColor=vColor*coverage; }";
        internal CombatParticleBatch()
        {
            try
            {
                _program = ZoneGl.LinkProgram(Vs, Fs, "combat particles");
                _screen = Gl.GetUniformLocation(_program, "uScreen");
                _vao = Gl.GenVao(); _vbo = Gl.GenBuffer();
                Gl.BindVertexArray(_vao); Gl.BindBuffer(Gl.ARRAY_BUFFER, _vbo);
                Gl.EnableVertexAttribArray(0); Gl.VertexAttribPointer(0, 2, Gl.FLOAT, 0, Stride*4, IntPtr.Zero);
                Gl.EnableVertexAttribArray(1); Gl.VertexAttribPointer(1, 2, Gl.FLOAT, 0, Stride*4, (IntPtr)8);
                Gl.EnableVertexAttribArray(2); Gl.VertexAttribPointer(2, 4, Gl.FLOAT, 0, Stride*4, (IntPtr)16);
                Gl.EnableVertexAttribArray(3); Gl.VertexAttribPointer(3, 1, Gl.FLOAT, 0, Stride*4, (IntPtr)32);
                Gl.BindVertexArray(0);
            }
            catch { Dispose(); throw; }
        }
        internal static bool Eligible(IReadOnlyList<CombatParticle> particles, float dx, float dy)
        {
            if (particles == null || particles.Count < 24 || particles.Count > MaxParticles ||
                !float.IsFinite(dx) || !float.IsFinite(dy)) return false;
            return GeometryEligible(particles,dx,dy);
        }
        // Geometry test independent of batch length; small groups can be accumulated.
        internal static bool GeometryEligible(IReadOnlyList<CombatParticle> particles,float dx,float dy)
        {
            if (particles == null || particles.Count == 0 || particles.Count > MaxParticles ||
                !float.IsFinite(dx) || !float.IsFinite(dy)) return false;
            foreach(var particle in particles)
            {
                if (!GeometryEligible(particle,dx,dy)) return false;
            }
            return true;
        }
        internal static bool GeometryEligible(CombatParticle p,float dx,float dy)
        {
            RectangleF b=p.Bounds;
            return (p.Shape==CombatParticleShape.Disc || p.Shape==CombatParticleShape.Glow) &&
                float.IsFinite(b.X+dx) && float.IsFinite(b.Y+dy) &&
                float.IsFinite(b.Right+dx) && float.IsFinite(b.Bottom+dy) &&
                b.Width>=1f && b.Height>=1f && b.Width<=256f && b.Height<=256f;
        }
        internal static int GlowCount(IReadOnlyList<CombatParticle> particles)
        {
            int n=0;
            foreach(var p in particles) if(p.Shape==CombatParticleShape.Glow) ++n;
            return n;
        }
        internal void Draw(IReadOnlyList<CombatParticle> particles, int screenWidth, int screenHeight, float dx, float dy)
        {
            int i = 0;
            foreach (var p in particles)
            {
                // Expand the quad for analytic AA coverage at the circle boundary.
                var b = p.Bounds;
                float hx = b.Width * 0.5f, hy = b.Height * 0.5f;
                float cx = b.X+dx+hx, cy = b.Y+dy+hy;
                float a = p.Color.A / 255f, r = p.Color.R / 255f * a, g = p.Color.G / 255f * a, bl = p.Color.B / 255f * a;
                for (int k=0; k<6; ++k)
                {
                    int corner = k == 0 ? 0 : k == 1 ? 1 : k == 2 || k == 3 ? 2 : k == 4 ? 1 : 3;
                    float x = ((corner & 1) == 0 ? -1f : 1f) * (hx+1f);
                    float y = ((corner & 2) == 0 ? -1f : 1f) * (hy+1f);
                    _vertices[i++] = cx+x; _vertices[i++] = cy+y;
                    _vertices[i++] = x/hx; _vertices[i++] = y/hy;
                    _vertices[i++] = r; _vertices[i++] = g; _vertices[i++] = bl; _vertices[i++] = a;
                    _vertices[i++] = p.Shape==CombatParticleShape.Glow ? 1f : 0f;
                }
            }
            Gl.UseProgram(_program); Gl.Uniform2f(_screen,screenWidth,screenHeight);
            Gl.BindVertexArray(_vao); Gl.BindBuffer(Gl.ARRAY_BUFFER,_vbo);
            Gl.BufferData(Gl.ARRAY_BUFFER,(IntPtr)(i*4),Marshal.UnsafeAddrOfPinnedArrayElement(_vertices,0),0x88E0u);
            Gl.DrawArrays(Gl.TRIANGLES,0,i/Stride);
            Gl.BindVertexArray(0);
        }
        public void Dispose()
        {
            Gl.DeleteBuf(_vbo); _vbo=0; Gl.DeleteVao(_vao); _vao=0;
            if (_program!=0) { Gl.DeleteProgram(_program); _program=0; }
        }
    }
}
