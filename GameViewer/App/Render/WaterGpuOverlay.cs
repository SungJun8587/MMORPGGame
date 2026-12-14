using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Core.Gfx;
namespace GameViewer.App.Render
{
    // Experimental isolated offscreen pass. UI thread only.
    internal sealed class WaterGpuOverlay : IDisposable
    {
        internal static bool Enabled => GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableGpuWater && GameViewer.Core.Config.EngineConfig.Current.Graphics.Enable3D;
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentDC();
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentContext();
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        private GlContext _ctx;
        private uint _program, _vao, _mask, _color, _fbo, _reflection;
        private Bitmap _bitmap;
        private byte[] _pixels;
        private int _w, _h;
        private bool _failed;
        private bool _hasFrame;
        private long _lastFrame;
        private float _wx, _wy, _ww, _wh, _rain, _storm;
        private bool _high;
        private float _sunX, _sunY, _night, _dusk;
        private float _mx, _my, _pxActor, _pyActor;
        private int _sw, _sh;
        private readonly System.Collections.Generic.Dictionary<string, int> _uniforms = new();
        private const string Vs = @"#version 330 core
uniform vec4 uWorldRect;
out vec2 vWorld;
void main(){
 vec2 c=vec2(float(gl_VertexID & 1),float((gl_VertexID >> 1)&1));
 vWorld=uWorldRect.xy+c*uWorldRect.zw;
 gl_Position=vec4(c*2.0-1.0,0.0,1.0);
}";
        private const string Fs = @"#version 330 core
in vec2 vWorld;
out vec4 oColor;
uniform sampler2D uWaterMask; // R8, raw byte mask: 16=water, 1/2/4/8=N/S/W/E
uniform sampler2D uReflection; // premultiplied atlas reflection, world anchored
uniform int uHasReflection;
uniform vec2 uMaskSize;
uniform float uTileSize;
uniform float uTime; // seconds, wrap at 200*pi
uniform int uQuality; // 0=off, 1=medium, 2=high
uniform vec4 uSun; // cast direction xy, night, dusk
uniform float uLight; // 0..1
uniform float uRain; // 0..1
uniform vec4 uActors; // hero.xy, pet.zw; absent actors far outside map
uniform float uStorm; // 0..1
// Approximate shore distance in tile units, including adjacent water cells.
float waterAt(ivec2 t) {
    if(any(lessThan(t,ivec2(0))) || any(greaterThanEqual(t,ivec2(uMaskSize)))) return 0.0;
    return (int(floor(texelFetch(uWaterMask,t,0).r*255.0+0.5)) & 16)!=0 ? 1.0 : 0.0;
}
// Local proximity waves: visual only, never modify collision or actor state.
float actorWave(vec2 p, vec2 actor, float strength, float footprint) {
    float d=length(p-actor);
    if(d>=6.0) return 0.0;
    float envelope=smoothstep(0.25,1.0,d)*(1.0-smoothstep(2.0,6.0,d));
    float phase=d*4.0-uTime*4.0;
    return strength*envelope*pow(0.5+0.5*cos(phase),8.0)*(1.0-smoothstep(0.35,1.3,footprint));
}
void main() {
    vec2 cell=vWorld/uTileSize;
    ivec2 tile=ivec2(floor(cell));
    vec2 dx=dFdx(vWorld), dy=dFdy(vWorld);
    float footprint=max(length(dx),length(dy));
    if(uQuality==0 || waterAt(tile)<0.5) discard;
    vec2 f=fract(cell);
    float edge=2.0;
    // Distance to nearby dry tile rectangles, continuous across water tile boundaries.
    for(int y=-1;y<=1;y++) for(int x=-1;x<=1;x++) {
        if(x==0 && y==0) continue;
        ivec2 d=ivec2(x,y);
        if(waterAt(tile+d)>0.5) continue;
        vec2 delta=max(abs(f-vec2(d)-0.5)-0.5,vec2(0.0));
        edge=min(edge,length(delta));
    }
    // Round the visual edge inward only: never draw on dry or bridge cells.
    float coverage=0.0;
    vec2 centered=cell-0.5;
    ivec2 c0=ivec2(floor(centered));
    vec2 cf=fract(centered);
    coverage=mix(mix(waterAt(c0),waterAt(c0+ivec2(1,0)),cf.x),
                 mix(waterAt(c0+ivec2(0,1)),waterAt(c0+ivec2(1,1)),cf.x),cf.y);
    float aa=clamp(footprint/uTileSize,0.025,0.20);
    float rounded=smoothstep(0.50-aa,0.64+aa,coverage);
    float shore=1.0-smoothstep(0.0,1.15,edge);
    float shoreFade=smoothstep(0.0,0.20,edge);
    float weather=max(clamp(uRain,0.0,1.0),clamp(uStorm,0.0,1.0));
    float light=clamp(uLight,0.0,1.0);
    float night=clamp(uSun.z,0.0,1.0), dusk=clamp(uSun.w,0.0,1.0)*(1.0-night);
    vec3 sunTint=mix(mix(vec3(1.0),vec3(1.0,0.78,0.55),dusk),vec3(0.55,0.68,0.92),night);
    vec2 p=vWorld;
    // Slow, world-anchored phase modulation breaks straight repeating bands.
    float drift=sin(dot(p,vec2(0.12,-0.09))+uTime*0.2);
    float q1=dot(p,vec2(0.85,1.35))+uTime*1.2+0.65*drift;
    float q2=dot(p,vec2(-1.7,0.65))-uTime*0.8+0.4*drift;
    float q3=dot(p,vec2(2.6,2.1))+uTime*1.6-0.5*drift;
    q1+=0.22*sin(dot(p,vec2(0.31,0.17))-uTime*0.4);
    q2+=0.28*sin(dot(p,vec2(-0.23,0.38))+uTime*0.6);
    float w1=sin(q1), w2=sin(q2), w3=sin(q3);
    vec2 slope=(1.0+weather*0.8)*(0.08*cos(q1)*vec2(0.85,1.35)+0.045*cos(q2)*vec2(-1.7,0.65));
    if(uQuality>=2) slope+=0.018*cos(q3)*vec2(2.6,2.1);
    vec3 n=normalize(vec3(-slope,1.0));
    float glint=pow(max(0.0,dot(n,normalize(vec3(-0.32*uSun.xy,1.0)))),mix(64.0,20.0,weather));
    float ripple=pow(clamp(0.5+0.22*w1+0.18*w2,0.0,1.0),5.0);
    // Suppress subpixel shimmer at distant zoom levels.
    float detail=1.0-smoothstep(0.8,3.0,footprint*2.0);
    ripple*=detail;
    // Broken foam bands move along the shore without crossing dry tiles.
    float foam=(1.0-smoothstep(0.025,0.15,max(0.0,edge+0.025*w2)))*smoothstep(-0.3,0.8,w1);
    if(uQuality>=2) {
        float band=1.0-smoothstep(0.018,0.065,abs(edge-(0.19+0.045*w2)));
        foam=max(foam,band*smoothstep(0.15,0.85,0.5+0.3*w1+0.2*w3)*0.55);
    }
    vec3 deep=vec3(0.045,0.24,0.32), shallow=vec3(0.22,0.52,0.48);
    vec3 surface=mix(deep,shallow,pow(shore,1.4));
    float bankWave=pow(0.5+0.5*cos(edge*18.0-uTime*2.0+0.6*w2),6.0)*shore*detail;
    float actorRipple=0.0;
    if(uQuality>=2) actorRipple=actorWave(p,uActors.xy,0.22,footprint)+actorWave(p,uActors.zw,0.12,footprint);
    surface=mix(surface,vec3(0.28,0.40,0.44),weather*0.55);
    float caustic=0.0;
    if(uQuality>=2) {
        // Intersecting refracted-light ridges, distorted by the existing waves.
        float ridgeA=1.0-smoothstep(0.04,0.28,abs(sin(q2+0.35*w1)));
        float ridgeB=1.0-smoothstep(0.04,0.28,abs(sin(q3+0.30*w2)));
        caustic=shore*(0.65*max(ridgeA,ridgeB)+0.35*ridgeA*ridgeB)*(1.0-weather*0.8);
    }
    // Analytic sky reflection, not a scene reflection texture.
    float fresnel=0.04+0.96*pow(1.0-clamp(dot(n,normalize(vec3(0.0,-0.72,0.69))),0.0,1.0),5.0);
    vec3 sky=mix(vec3(0.12,0.21,0.31),vec3(0.56,0.76,0.88),light);
    sky=mix(sky,vec3(0.37,0.43,0.48),weather*0.65);
    sky*=sunTint;
    surface=mix(surface,sky,clamp(fresnel*(1.0-0.65*shore),0.0,0.35));
    float reflected=0.0;
    if(uHasReflection!=0 && uQuality>=2) {
        vec2 worldSize=uMaskSize*uTileSize;
        vec2 rp=p+vec2(0.34*w1+0.16*w3,0.18*w2)*(1.0+weather);
        vec2 uv=rp/worldSize;
        if(all(greaterThanEqual(uv,vec2(0.0))) && all(lessThan(uv,vec2(1.0)))) {
            vec4 r=texture(uReflection,uv);
            reflected=clamp(r.a*0.58*(1.0-0.45*weather)*(0.65+0.35*detail)*(1.0-0.30*shore),0.0,0.58);
            surface=mix(surface,r.rgb/max(r.a,0.001)*vec3(0.65,0.82,0.88)*sunTint,reflected);
        }
    }
    // Dark contact band suggests submerged stone at the water boundary.
    float contact=1.0-smoothstep(0.02,0.24,edge);
    surface*=1.0-0.30*contact;
    caustic*=detail;
    surface*=mix(0.62,1.0,light);
    float highlight=clamp((0.24*glint+0.45*ripple+0.30*caustic+0.38*foam+0.12*bankWave+actorRipple)*light,0.0,0.75);
    vec3 c=mix(surface,vec3(0.83,0.96,0.94)*sunTint,highlight);
    float a=clamp(0.19+0.14*shore+0.35*reflected+light*(0.07*ripple+0.05*glint+0.10*foam+0.04*caustic+0.05*bankWave+0.12*actorRipple),0.0,0.72);
    a*=shoreFade*rounded; // blend into baked shoreline instead of a hard tile edge
    oColor=vec4(c*a,a);
}";
        private static uint Compile(uint type, string source)
        {
            uint s=Gl.CreateShader(type);
            try { Gl.ShaderSource(s,1,new[]{source},null); Gl.CompileShader(s); Gl.GetShaderiv(s,Gl.COMPILE_STATUS,out int ok);
                if(ok==0){var log=new StringBuilder(2048); Gl.GetShaderInfoLog(s,log.Capacity,out int len,log); throw new InvalidOperationException(log.ToString());} return s; }
            catch { Gl.DeleteShader(s); throw; }
        }
        private void Init(byte[] mask,int mw,int mh, Bitmap reflection)
        {
            _ctx=new GlContext(); _ctx.Create();
            uint vs=0,fs=0;
            try { vs=Compile(Gl.VERTEX_SHADER,Vs); fs=Compile(Gl.FRAGMENT_SHADER,Fs); _program=Gl.CreateProgram(); Gl.AttachShader(_program,vs); Gl.AttachShader(_program,fs); Gl.LinkProgram(_program); Gl.GetProgramiv(_program,Gl.LINK_STATUS,out int ok); if(ok==0) throw new InvalidOperationException("Water program link failed"); }
            finally { if(vs!=0) Gl.DeleteShader(vs); if(fs!=0) Gl.DeleteShader(fs); }
            _vao=Gl.GenVao(); _mask=Gl.GenTexture(); _color=Gl.GenTexture(); _fbo=Gl.GenFbo();
            Gl.BindTexture(Gl.TEXTURE_2D,_mask); Filter(); Gl.PixelStorei(Gl.UNPACK_ALIGNMENT,1);
            var pin=GCHandle.Alloc(mask,GCHandleType.Pinned);
            try { Gl.TexImage2D(Gl.TEXTURE_2D,0,0x8229,mw,mh,0,0x1903,Gl.UNSIGNED_BYTE,pin.AddrOfPinnedObject()); }
            finally { pin.Free(); Gl.PixelStorei(Gl.UNPACK_ALIGNMENT,4); }
            if(reflection!=null) {
                _reflection=Gl.GenTexture(); Gl.BindTexture(Gl.TEXTURE_2D,_reflection); Filter();
                Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MIN_FILTER,Gl.LINEAR);
                Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MAG_FILTER,Gl.LINEAR);
                var bd=reflection.LockBits(new Rectangle(0,0,reflection.Width,reflection.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
                try { Gl.TexImage2D(Gl.TEXTURE_2D,0,(int)Gl.RGBA8,reflection.Width,reflection.Height,0,Gl.BGRA,Gl.UNSIGNED_BYTE,bd.Scan0); }
                finally { reflection.UnlockBits(bd); }
            }
        }
        private static void Filter(){ Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MIN_FILTER,Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_MAG_FILTER,Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_WRAP_S,Gl.CLAMP_TO_EDGE); Gl.TexParameteri(Gl.TEXTURE_2D,Gl.TEXTURE_WRAP_T,Gl.CLAMP_TO_EDGE); }
        private int Loc(string name)
        {
            if (!_uniforms.TryGetValue(name, out int location))
                _uniforms[name] = location = Gl.GetUniformLocation(_program, name);
            return location;
        }
        internal long CpuBufferBytes => (_pixels?.LongLength ?? 0) + (_bitmap == null ? 0 : (long)_bitmap.Width * _bitmap.Height * 4);
        internal bool TryDraw(IGfx g,byte[] mask,int mw,int mh,float tile,int sw,int sh,float wx,float wy,float ww,float wh,long now,bool high,float rain,float storm, Bitmap reflection,float mx,float my,float pxActor,float pyActor,int left,int top,float night,float dusk)
        {
            if(_failed || sw<=0 || sh<=0 || ww<=0 || wh<=0) return false;
            // Actor waves have a six-world-unit support radius. Canonicalize
            // distant actors so their movement cannot invalidate this crop.
            if (mx < wx - 6f || mx > wx + ww + 6f || my < wy - 6f || my > wy + wh + 6f)
                mx = my = -1000f;
            if (pxActor < wx - 6f || pxActor > wx + ww + 6f || pyActor < wy - 6f || pyActor > wy + wh + 6f)
                pxActor = pyActor = -1000f;
            // Reuse only an exactly aligned frame; camera movement invalidates it.
            long interval = high ? 33 : 50;
            float sunX=ShadowStyle.CastX, sunY=ShadowStyle.CastY;
            night=Math.Clamp(night,0f,1f); dusk=Math.Clamp(dusk,0f,1f);
            if (_hasFrame && now >= _lastFrame && now - _lastFrame < interval &&
                sw == _sw && sh == _sh && wx == _wx && wy == _wy && ww == _ww && wh == _wh &&
                high == _high && Math.Abs(sunX-_sunX)<.01f && Math.Abs(sunY-_sunY)<.01f && Math.Abs(night-_night)<.01f && Math.Abs(dusk-_dusk)<.01f && (!high || (Math.Abs(mx-_mx)<.15f && Math.Abs(my-_my)<.15f && Math.Abs(pxActor-_pxActor)<.15f && Math.Abs(pyActor-_pyActor)<.15f)) && Math.Abs(rain - _rain) < .02f && Math.Abs(storm - _storm) < .02f)
            {
                g.DrawImage(_bitmap, left, top, sw, sh);
                return true;
            }
            _hasFrame = false;
            IntPtr dc=wglGetCurrentDC(),rc=wglGetCurrentContext();
            try {
                if(_ctx==null) Init(mask,mw,mh,reflection); else _ctx.EnsureCurrent();
                float scale=Math.Min(high ? 0.75f : 0.5f,(high ? 1024f : 768f)/Math.Max(sw,sh)); int w=Math.Max(1,(int)(sw*scale)),h=Math.Max(1,(int)(sh*scale));
                if(_bitmap==null || w!=_w || h!=_h){ _bitmap?.Dispose(); _bitmap=new Bitmap(w,h,PixelFormat.Format32bppPArgb); _pixels=null; _w=w;_h=h;
                    Gl.BindTexture(Gl.TEXTURE_2D,_color); Filter(); Gl.TexImage2D(Gl.TEXTURE_2D,0,(int)Gl.RGBA8,w,h,0,Gl.RGBA,Gl.UNSIGNED_BYTE,IntPtr.Zero);
                    Gl.BindFramebuffer(Gl.FRAMEBUFFER,_fbo); Gl.FramebufferTexture2D(Gl.FRAMEBUFFER,Gl.COLOR_ATTACHMENT0,Gl.TEXTURE_2D,_color,0);
                    if(Gl.CheckFramebufferStatus(Gl.FRAMEBUFFER)!=Gl.FRAMEBUFFER_COMPLETE) throw new InvalidOperationException("Water FBO incomplete"); }
                Gl.BindFramebuffer(Gl.FRAMEBUFFER,_fbo); Gl.Viewport(0,0,w,h); Gl.Disable(Gl.BLEND); Gl.Disable(Gl.DEPTH_TEST); Gl.Disable(Gl.SCISSOR_TEST); Gl.Disable(Gl.CULL_FACE); Gl.ClearColor(0,0,0,0); Gl.Clear(Gl.COLOR_BUFFER_BIT);
                Gl.UseProgram(_program); Gl.BindVertexArray(_vao); Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D,_mask);
                Gl.ActiveTexture(Gl.TEXTURE0+1u); Gl.BindTexture(Gl.TEXTURE_2D,_reflection); Gl.Uniform1i(Loc("uReflection"),1); Gl.Uniform1i(Loc("uHasReflection"),_reflection!=0?1:0); Gl.ActiveTexture(Gl.TEXTURE0);
                Gl.Uniform4f(Loc("uSun"),sunX,sunY,night,dusk);
                Gl.Uniform4f(Loc("uActors"),mx,my,pxActor,pyActor);
                Gl.Uniform1i(Loc("uWaterMask"),0); Gl.Uniform2f(Loc("uMaskSize"),mw,mh); Gl.Uniform1f(Loc("uTileSize"),tile); Gl.Uniform1f(Loc("uTime"),(float)(now/1000.0%(200*Math.PI))); Gl.Uniform1i(Loc("uQuality"),high?2:1); Gl.Uniform1f(Loc("uLight"),Math.Clamp((1f-.35f*rain-.45f*storm)*(1f-.55f*night),.2f,1f)); Gl.Uniform1f(Loc("uRain"),rain); Gl.Uniform1f(Loc("uStorm"),storm); Gl.Uniform4f(Loc("uWorldRect"),wx,wy,ww,wh);
                Gl.DrawArrays(Gl.TRIANGLE_STRIP,0,4); Gl.ReadBuffer(Gl.COLOR_ATTACHMENT0); Gl.PixelStorei(Gl.PACK_ALIGNMENT,1);
                // The shader writes top-down world rows in GL readback order.
                // Read directly into tightly packed bitmap storage; retain a
                // staging fallback for unusual bitmap strides.
                var bd=_bitmap.LockBits(new Rectangle(0,0,w,h),ImageLockMode.WriteOnly,PixelFormat.Format32bppPArgb);
                try
                {
                    int rowBytes=checked(w*4);
                    if (bd.Stride == rowBytes)
                        Gl.ReadPixels(0,0,w,h,Gl.BGRA,Gl.UNSIGNED_BYTE,bd.Scan0);
                    else
                    {
                        _pixels ??= GC.AllocateUninitializedArray<byte>(checked(rowBytes*h), pinned: true);
                        Gl.ReadPixels(0,0,w,h,Gl.BGRA,Gl.UNSIGNED_BYTE,Marshal.UnsafeAddrOfPinnedArrayElement(_pixels,0));
                        for(int y=0;y<h;y++)
                            Marshal.Copy(_pixels,y*rowBytes,IntPtr.Add(bd.Scan0,y*bd.Stride),rowBytes);
                    }
                    if(Gl.GetError()!=0) throw new InvalidOperationException("Water GL error");
                }
                finally { _bitmap.UnlockBits(bd); }
                GfxImages.Touch(_bitmap);
                _lastFrame = now; _sw = sw; _sh = sh;
                _wx = wx; _wy = wy; _ww = ww; _wh = wh;
                _mx=mx; _my=my; _pxActor=pxActor; _pyActor=pyActor;
                _sunX=sunX; _sunY=sunY; _night=night; _dusk=dusk;
                _rain = rain; _storm = storm; _high = high; _hasFrame = true;
            } catch(Exception ex){ _failed=true; ReleaseContext(); Console.Error.WriteLine("GPU water fallback: "+ex.Message); return false; }
            finally { wglMakeCurrent(dc,rc); }
            g.DrawImage(_bitmap,left,top,sw,sh); return true;
        }
        private void ReleaseContext()
        {
            // Destroying the isolated context releases its unshared GL objects.
            try { _ctx?.Dispose(); }
            catch (Exception ex) { Console.Error.WriteLine("GPU water cleanup: " + ex.Message); }
            finally { _hasFrame = false; _uniforms.Clear(); _ctx = null; _program = _vao = _mask = _color = _fbo = _reflection = 0;
                _bitmap?.Dispose(); _bitmap = null; _pixels = null; _w = _h = 0; }
        }
        public void Dispose()
        {
            _failed = true;
            if (_ctx == null && _bitmap == null) return;
            IntPtr dc = wglGetCurrentDC(), rc = wglGetCurrentContext();
            try { ReleaseContext(); }
            finally { wglMakeCurrent(dc, rc); }
        }
    }
}
