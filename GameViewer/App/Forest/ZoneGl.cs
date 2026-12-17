//***************************************************************************
// ZoneGl.cs : 게임 창(컨트롤)에 OpenGL 로 직접 그린다.
//   1) 지면: ZoneGroundTex(위에서 본 바닥 그림)를 원근 카메라(ZoneCamera)가 보는 지면 사각형에 입힌다.
//   2) 겹쳐 그리기: GDI+ 로 그린 한 프레임(스프라이트/이펙트/HUD/창, 투명 배경, 곱해진 알파)을 텍스처로 올려 그 위에 합성한다.
//   예전처럼 GL 을 숨은 FBO 에 그리고 glReadPixels 로 가져오는 비용이 없다. 올리는 것은 GDI 프레임 한 장뿐이다.
//   UI 스레드에서만 부른다. 만들기에 성공하기 전에는 창의 픽셀 포맷을 건드리지 않는다(실패해도 GDI 로 계속할 수 있게).
//***************************************************************************
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using GameViewer.App.Render;
using Core.Ui;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    internal sealed class ZoneGl : IDisposable
    {
        private const string GroundVs = @"#version 330 core
uniform mat4 uVP;
uniform vec4 uRect;
out vec2 vUv;
out vec2 vWorld;
void main()
{
    vec2 c = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    vUv = c;
    vec2 w = uRect.xy + c * uRect.zw;
    vWorld = w;
    gl_Position = uVP * vec4(w.x, w.y, 0.0, 1.0);
}";
        private const string GroundFs = @"#version 330 core
uniform sampler2D uTex;
uniform vec2 uTarget;
uniform vec3 uFogColor;
uniform vec2 uFogRange;
uniform float uHqLight;
in vec2 vUv;
in vec2 vWorld;
out vec4 oColor;
void main()
{
    vec3 c = texture(uTex, vUv).rgb;
    // Subtle linear-light ambient and warm daylight, without modifying cached pixels.
    if (uHqLight > 0.0) {
        vec3 linearColor = pow(max(c, vec3(0.0)), vec3(2.2));
        vec3 lit = linearColor * vec3(1.06, 1.035, 0.98);
        lit += vec3(0.012, 0.014, 0.019) * (1.0 - linearColor);
        c = mix(c, pow(clamp(lit, 0.0, 1.0), vec3(1.0/2.2)), uHqLight);
    }
    float f = smoothstep(uFogRange.x, uFogRange.y, distance(vWorld, uTarget));
    oColor = vec4(mix(c, uFogColor, f * 0.85), 1.0);
}";
        private const string OverlayVs = @"#version 330 core
out vec2 vUv;
void main()
{
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vUv = vec2(p.x, 1.0 - p.y);
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";
        private const string OverlayFs = @"#version 330 core
uniform sampler2D uTex;
uniform int uBottomLeft;
in vec2 vUv;
out vec4 oColor;
void main()
{
    vec2 uv = uBottomLeft != 0 ? vec2(vUv.x, 1.0 - vUv.y) : vUv;
    oColor = texture(uTex, uv);
}";

        /// <summary>존 화면을 3D 지면(GL 직접 출력)으로 그릴지. 기본은 2D 지면이고, 환경변수 GAMEVIEWER_3DZONE 을 주면 켠다(GAMEVIEWER_NO3DZONE / GAMEVIEWER_NO3D 가 있으면 항상 끈다).
        /// 3D 영웅/몬스터(MonsterGl)는 이 값과 상관없이 켜져 있다.</summary>
        public static bool Enabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.Enable3DZone && GameViewer.Core.Config.EngineConfig.Current.Graphics.Enable3D;

        // FBO textures use bottom-left UVs, unlike uploaded GDI bitmaps.
        private const string PostFs = @"#version 330 core
uniform sampler2D uTex;
uniform vec2 uStep;
uniform float uBloom;
in vec2 vUv;
out vec4 oColor;
vec3 bright(vec2 uv) {
    vec3 c = texture(uTex, clamp(uv, vec2(0.0), vec2(1.0))).rgb;
    return c * smoothstep(0.72, 0.98, max(c.r, max(c.g, c.b)));
}
void main() {
    vec2 uv = vec2(vUv.x, 1.0-vUv.y);
    vec3 c = texture(uTex, uv).rgb;
    vec3 b = bright(uv)*0.25;
    for(int y=-1;y<=1;y++) for(int x=-1;x<=1;x++) {
        if(x==0 && y==0) continue;
        b += bright(uv+vec2(float(x),float(y))*uStep)*0.09375;
    }
    float l = dot(c, vec3(0.2126,0.7152,0.0722));
    c = mix(vec3(l), c, 1.035);
    oColor = vec4(clamp(c + b*uBloom*(1.0-c),0.0,1.0),1.0);
}";
        private readonly bool _postEnabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnablePostProcessing;
        private bool _postFailed;
        private uint _postProgram;
        private int _postTex, _postStep, _postBloom;
        private GlContext _ctx;
        private static GlContext _shareSource;
        internal static GlContext ShareSource => _shareSource != null && _shareSource.IsCreated ? _shareSource : null;
        private uint _progGround, _progOverlay, _vao, _texGround, _texOverlay;
        private int _groundVersion = -1, _overlayW, _overlayH;
        private int _groundW, _groundH;
        private float? _groundAnisotropy;
        private ZoneGroundTex _groundOwner;
        private readonly bool _reuseGroundStorage = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqGpuCache;
        public long GroundStorageAllocations { get; private set; }
        public long GroundStorageUpdates { get; private set; }
        public long GroundUploadBytes { get; private set; }
        private int _locVP, _locRect, _locGroundTex, _locOverlayTex, _locOverlayOrigin, _locTarget, _locFogColor, _locFogRange;
        private int _locHqLight;
        private readonly bool _hqLight = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqLight;
        private int _errors;
        private bool _swapSet;
        // Opt-in presentation FBO; owned by this display context only.
        private readonly bool _sceneEnabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableSceneFramebuffer;
        private uint _sceneFbo, _sceneColor;
        private int _sceneW, _sceneH;
        private bool _sceneFailed;

        private void ReleaseScene()
        {
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
            Gl.DeleteFbo(_sceneFbo); _sceneFbo = 0;
            Gl.DeleteTex(_sceneColor); _sceneColor = 0;
            _sceneW = _sceneH = 0;
        }

        private bool BeginScene(int w, int h, int quality)
        {
            if ((!_sceneEnabled && (!_postEnabled || _postFailed || quality == 0)) || _sceneFailed || w <= 0 || h <= 0)
            {
                if (_sceneFbo != 0) ReleaseScene();
                return false;
            }
            try
            {
                if (_sceneFbo == 0 || _sceneW != w || _sceneH != h)
                {
                    Gl.GetIntegerv(0x0D33u, out int limit); // GL_MAX_TEXTURE_SIZE
                    if (w > limit || h > limit) throw new InvalidOperationException("Scene texture exceeds GPU limit");
                    ReleaseScene();
                    _sceneFbo = Gl.GenFbo(); _sceneColor = Gl.GenTexture();
                    if (_sceneFbo == 0 || _sceneColor == 0) throw new InvalidOperationException("Scene allocation failed");
                    Gl.ActiveTexture(Gl.TEXTURE0);
                    Gl.BindTexture(Gl.TEXTURE_2D, _sceneColor);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, w, h, 0, Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                    Gl.BindFramebuffer(Gl.FRAMEBUFFER, _sceneFbo);
                    Gl.FramebufferTexture2D(Gl.FRAMEBUFFER, Gl.COLOR_ATTACHMENT0, Gl.TEXTURE_2D, _sceneColor, 0);
                    if (Gl.CheckFramebufferStatus(Gl.FRAMEBUFFER) != Gl.FRAMEBUFFER_COMPLETE || Gl.GetError() != 0)
                        throw new InvalidOperationException("Scene framebuffer incomplete");
                    _sceneW = w; _sceneH = h;
                }
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, _sceneFbo);
                return true;
            }
            catch (Exception ex)
            {
                _sceneFailed = true;
                ReleaseScene();
                Console.Error.WriteLine("Scene FBO fallback: " + ex.Message);
                return false;
            }
        }

        private bool TryPost(int w, int h, int quality)
        {
            if (!_postEnabled || _postFailed || quality == 0) return false;
            try
            {
                if (_postProgram == 0)
                {
                    _postProgram = Link(OverlayVs, PostFs, "scene post");
                    _postTex = Gl.GetUniformLocation(_postProgram, "uTex");
                    _postStep = Gl.GetUniformLocation(_postProgram, "uStep");
                    _postBloom = Gl.GetUniformLocation(_postProgram, "uBloom");
                }
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                Gl.Disable(Gl.BLEND); Gl.Disable(Gl.SCISSOR_TEST);
                Gl.ActiveTexture(Gl.TEXTURE0);
                Gl.BindTexture(Gl.TEXTURE_2D, _sceneColor);
                Gl.UseProgram(_postProgram);
                Gl.Uniform1i(_postTex, 0);
                Gl.Uniform2f(_postStep, 3f / w, 3f / h);
                Gl.Uniform1f(_postBloom, quality == 2 ? GameViewer.Core.Config.EngineConfig.Current.PostProcessing.HighBloomStrength : GameViewer.Core.Config.EngineConfig.Current.PostProcessing.MediumBloomStrength);
                Gl.BindVertexArray(_vao);
                Gl.DrawArrays(Gl.TRIANGLES, 0, 3);
                if (Gl.GetError() != 0) throw new InvalidOperationException("Post FX draw failed");
                return true;
            }
            catch (Exception ex)
            {
                _postFailed = true;
                if (_postProgram != 0) { Gl.UseProgram(0); Gl.DeleteProgram(_postProgram); _postProgram = 0; }
                Console.Error.WriteLine("Post FX fallback: " + ex.Message);
                return false;
            }
        }

        private void PresentScene(int w, int h)
        {
            // Same orientation and size; no CPU readback or texture feedback.
            Gl.Disable(Gl.SCISSOR_TEST);
            Gl.BindFramebuffer(0x8CA8u, _sceneFbo); // GL_READ_FRAMEBUFFER
            Gl.BindFramebuffer(0x8CA9u, 0); // GL_DRAW_FRAMEBUFFER
            Gl.ReadBuffer(Gl.COLOR_ATTACHMENT0);
            Gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, Gl.COLOR_BUFFER_BIT, Gl.NEAREST);
            Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
        }
        private GlUiCanvas _ui;
        /// <summary>GL UI 그리기가 한 번이라도 실패하면 true(이후로는 GDI 가 UI 를 그린다).</summary>
        public bool UiFailed { get; private set; }
        public string Info { get; private set; }
        public string LastError { get; private set; }

        /// <summary>
        /// 숨은 창에서 GL 자원을 모두 만들어 검사한 뒤, 마지막에 hwnd 창에 연결한다. 어느 단계든 실패하면 null(창은 건드리지 않았거나 그대로).
        /// </summary>
        public static ZoneGl TryCreate(IntPtr hwnd, out string error)
        {
            error = null;
            ZoneGl z = new ZoneGl();
            try
            {
                z._ctx = new GlContext();
                bool shared = SharedRenderContext.Create(z._ctx, MonsterGl.ShareSource, Console.Error.WriteLine);
                z.Info = z._ctx.Description + (shared ? " / shared WGL" : " / independent WGL");
                z._progGround = Link(GroundVs, GroundFs, "zone ground"); z._progOverlay = Link(OverlayVs, OverlayFs, "zone overlay");
                z._locVP = Gl.GetUniformLocation(z._progGround, "uVP"); z._locRect = Gl.GetUniformLocation(z._progGround, "uRect"); z._locGroundTex = Gl.GetUniformLocation(z._progGround, "uTex");
                z._locTarget = Gl.GetUniformLocation(z._progGround, "uTarget"); z._locFogColor = Gl.GetUniformLocation(z._progGround, "uFogColor"); z._locFogRange = Gl.GetUniformLocation(z._progGround, "uFogRange");
                z._locHqLight = Gl.GetUniformLocation(z._progGround, "uHqLight");
                z._locOverlayTex = Gl.GetUniformLocation(z._progOverlay, "uTex");
                z._locOverlayOrigin = Gl.GetUniformLocation(z._progOverlay, "uBottomLeft");
                z._vao = Gl.GenVao();
                z._texGround = Gl.GenTexture(); z._texOverlay = Gl.GenTexture();
                Gl.BindTexture(Gl.TEXTURE_2D, z._texOverlay);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                if (Gl.GetError() != 0) throw new InvalidOperationException("GL 초기화 중 오류");
                if (!z._ctx.AttachDisplay(hwnd)) throw new InvalidOperationException("게임 창에 OpenGL 을 연결하지 못했습니다.");
                _shareSource = z._ctx;
                return z;
            }
            catch (Exception ex)
            {
                error = ex.Message; z.Dispose(); return null;
            }
        }

        private static uint Compile(uint type, string src, string what)
        {
            uint sh = Gl.CreateShader(type);
            Gl.ShaderSource(sh, 1, new[] { src }, null);
            Gl.CompileShader(sh);
            int ok; Gl.GetShaderiv(sh, Gl.COMPILE_STATUS, out ok);
            if (ok == 0)
            {
                int len; StringBuilder log = new StringBuilder(2048); Gl.GetShaderInfoLog(sh, log.Capacity, out len, log);
                Gl.DeleteShader(sh);
                throw new InvalidOperationException(what + " 셰이더 컴파일 실패: " + log);
            }
            return sh;
        }

        internal static uint LinkProgram(string vs, string fs, string name) { return Link(vs, fs, name); }

        private static uint Link(string vs, string fs, string name)
        {
            uint v = 0, f = 0, p = 0;
            bool linked = false;
            try
            {
                v = Compile(Gl.VERTEX_SHADER, vs, name + ".vs");
                f = Compile(Gl.FRAGMENT_SHADER, fs, name + ".fs");
                p = Gl.CreateProgram();
                if (p == 0) throw new InvalidOperationException(name + " program allocation failed");
                Gl.AttachShader(p, v); Gl.AttachShader(p, f); Gl.LinkProgram(p);
                Gl.GetProgramiv(p, Gl.LINK_STATUS, out int ok);
                if (ok == 0)
                {
                    StringBuilder log = new StringBuilder(2048);
                    Gl.GetProgramInfoLog(p, log.Capacity, out int len, log);
                    throw new InvalidOperationException(name + " program link failed: " + log);
                }
                linked = true;
                return p;
            }
            finally
            {
                if (!linked && p != 0) Gl.DeleteProgram(p);
                if (v != 0) Gl.DeleteShader(v);
                if (f != 0) Gl.DeleteShader(f);
            }
        }

        private static IntPtr Lock(Bitmap bmp, PixelFormat pf, out BitmapData bd)
        {
            bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, pf);
            return bd.Scan0;
        }

        private void UploadGround(ZoneGroundTex g)
        {
            Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D, _texGround);
            BitmapData bd; IntPtr p = Lock(g.Bmp, PixelFormat.Format32bppArgb, out bd);
            try
            {
                if (bd.Stride != g.Bmp.Width * 4) throw new InvalidOperationException("지면 그림의 줄 간격이 예상과 다릅니다.");
                Gl.PixelStorei(Gl.UNPACK_ALIGNMENT, 4);
                bool reuse = _reuseGroundStorage && _groundW == g.Bmp.Width && _groundH == g.Bmp.Height;
                if (reuse)
                    Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, g.Bmp.Width, g.Bmp.Height, Gl.BGRA, Gl.UNSIGNED_BYTE, p);
                else
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, g.Bmp.Width, g.Bmp.Height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, p);
                uint error = Gl.GetError();
                if (error != 0)
                {
                    _groundW = _groundH = 0;
                    _groundOwner = null;
                    throw new InvalidOperationException("Ground texture upload failed: 0x" + error.ToString("X"));
                }
                _groundW = g.Bmp.Width; _groundH = g.Bmp.Height;
                if (reuse) ++GroundStorageUpdates; else ++GroundStorageAllocations;
                GroundUploadBytes += (long)_groundW * _groundH * 4;
            }
            finally { g.Bmp.UnlockBits(bd); }
            Gl.GenerateMipmap(Gl.TEXTURE_2D);
            uint mipError = Gl.GetError();
            if (mipError != 0)
            {
                _groundW = _groundH = 0;
                _groundOwner = null;
                throw new InvalidOperationException("Ground mipmap generation failed: 0x" + mipError.ToString("X"));
            }
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.LINEAR_MIPMAP_LINEAR); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.LINEAR);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE); Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
            if (!_groundAnisotropy.HasValue)
            {
                float maxA; Gl.GetFloatv(Gl.MAX_TEXTURE_MAX_ANISOTROPY, out maxA);
                uint queryError = Gl.GetError();
                float requested = GameViewer.Core.Config.EngineConfig.Current.Graphics.HqAnisotropy;
                _groundAnisotropy = queryError == 0 && maxA >= 2f ? Math.Max(1f, Math.Min(requested, maxA)) : 0f;
                if (_groundAnisotropy.Value > 0f)
                    Gl.TexParameterf(Gl.TEXTURE_2D, Gl.TEXTURE_MAX_ANISOTROPY, _groundAnisotropy.Value);
            }
            Gl.GetError();                                          // 비등방성 확장이 없으면 생기는 오류는 무시
            _groundVersion = g.Version;
            _groundOwner = g;
        }

        private static string SampleBack(int w, int h)
        {
            Gl.GetIntegerv(0x8CAA, out int readFbo);
            Gl.GetIntegerv(0x0C02, out int readBuffer);
            Gl.GetIntegerv(0x88ED, out int packBuffer);
            Gl.GetIntegerv(0x0D05, out int alignment);
            Gl.GetIntegerv(0x0D02, out int rowLength);
            Gl.GetIntegerv(0x0D03, out int skipRows);
            Gl.GetIntegerv(0x0D04, out int skipPixels);
            IntPtr pixel = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            try
            {
                Gl.BindFramebuffer(0x8CA8, 0); // READ_FRAMEBUFFER
                Gl.ReadBuffer(0x0405); // BACK
                Gl.BindBuffer(0x88EB, 0); // PIXEL_PACK_BUFFER
                Gl.PixelStorei(0x0D05, 1); Gl.PixelStorei(0x0D02, 0);
                Gl.PixelStorei(0x0D03, 0); Gl.PixelStorei(0x0D04, 0);
                var result = new StringBuilder();
                for (int y = 1; y <= 5; y++) for (int x = 1; x <= 5; x++)
                {
                    System.Runtime.InteropServices.Marshal.WriteInt32(pixel, 0);
                    Gl.ReadPixels((int)((long)w*x/6), h-1-(int)((long)h*y/6), 1, 1, Gl.RGBA, Gl.UNSIGNED_BYTE, pixel);
                    result.Append(System.Runtime.InteropServices.Marshal.ReadInt32(pixel).ToString("X8")).Append(',');
                }
                return result.ToString();
            }
            finally
            {
                Gl.PixelStorei(0x0D05, alignment); Gl.PixelStorei(0x0D02, rowLength);
                Gl.PixelStorei(0x0D03, skipRows); Gl.PixelStorei(0x0D04, skipPixels);
                Gl.BindBuffer(0x88EB, (uint)packBuffer);
                Gl.BindFramebuffer(0x8CA8, (uint)readFbo); Gl.ReadBuffer((uint)readBuffer);
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pixel);
            }
        }

        private void UploadOverlay(Bitmap frame)
        {
            Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D, _texOverlay);
            Gl.BindBuffer(0x88EC, 0); // PIXEL_UNPACK_BUFFER
            Gl.PixelStorei(0x0CF2, 0); Gl.PixelStorei(0x0CF3, 0); Gl.PixelStorei(0x0CF4, 0);
            BitmapData bd; IntPtr p = Lock(frame, PixelFormat.Format32bppPArgb, out bd);
            try
            {
                Gl.PixelStorei(Gl.UNPACK_ALIGNMENT, 4);
                if (frame.Width != _overlayW || frame.Height != _overlayH)
                {
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, frame.Width, frame.Height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, p);
                    _overlayW = frame.Width; _overlayH = frame.Height;
                }
                else Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, frame.Width, frame.Height, Gl.BGRA, Gl.UNSIGNED_BYTE, p);
            }
            finally { frame.UnlockBits(bd); }
        }

        /// <summary>
        /// 한 프레임을 창에 올린다. cam/ground 가 있으면 지면을 원근으로 그리고(없으면 검은 바탕), 그 위에 overlay(PArgb 프레임)를 합성한다.
        /// 이미 그린 프레임이 있고 clear 색은 지면 밖(멀리)이 비칠 때의 색이다.
        /// </summary>
        public bool Present(int w, int h, ZoneCamera cam, ZoneGroundTex ground, Bitmap overlay, float clearR, float clearG, float clearB, Action<IUiCanvas> uiDraw = null, int quality = 2, Action<string> diagnostic = null,
            GpuTextureHandle gpuGround = null, Bitmap transparentOverlay = null)
        {
            if (w <= 0 || h <= 0 || _ctx == null || !_ctx.BeginDisplay()) return false;
            try
            {
                if (!_swapSet) { _swapSet = true; _ctx.SetSwapInterval(1); }                     // 수직 동기화(확장이 없으면 무시)
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                bool scene = BeginScene(w, h, quality);
                if (diagnostic != null) diagnostic($"GL-BEGIN current={_ctx.DisplayCurrent} scene={scene} size={w}x{h} error=0x{Gl.GetError():X}");
                Gl.Viewport(0, 0, w, h);
                Gl.Disable(Gl.SCISSOR_TEST);
                Gl.Disable(Gl.DEPTH_TEST); Gl.Disable(Gl.CULL_FACE); Gl.Disable(Gl.BLEND);
                Gl.ClearColor(clearR, clearG, clearB, 1f); Gl.Clear(Gl.COLOR_BUFFER_BIT);
                if (cam != null && ground != null && ground.Bmp != null)
                {
                    if (!ReferenceEquals(_groundOwner, ground) || _groundVersion != ground.Version) UploadGround(ground);
                    Gl.ActiveTexture(Gl.TEXTURE0); Gl.BindTexture(Gl.TEXTURE_2D, _texGround);
                    Gl.UseProgram(_progGround);
                    Gl.Mat(_locVP, cam.ViewProj());
                    Gl.Uniform4f(_locRect, ground.OriginX, ground.OriginY, ground.WorldW, ground.WorldH);
                    Gl.Uniform1i(_locGroundTex, 0);
                    Gl.Uniform2f(_locTarget, cam.TargetX, cam.TargetY);
                    Gl.Uniform1f(_locHqLight, _hqLight && quality > 0 && GameViewer.Core.Logic.ZoneTheme.CurrentZoneId == 1 ? (quality == 2 ? 1f : 0.5f) : 0f);
                    Gl.Uniform3f(_locFogColor, clearR, clearG, clearB);
                    Gl.Uniform2f(_locFogRange, ZoneCamera.GroundRange * 0.45f, ZoneCamera.GroundRange);          // 멀어질수록 지면 밖 색으로 풀려 먼 가장자리가 보이지 않게 한다
                    Gl.BindVertexArray(_vao); Gl.DrawArrays(Gl.TRIANGLE_STRIP, 0, 4);
                }
                // RQ04E3C: opt-in flat ground composition. The original overlay is
                // the complete CPU fallback; never substitute a partial CPU frame.
                bool requireHybrid = gpuGround != null && overlay == null;
                uint groundName = 0;
                bool hybrid = cam == null && ground == null && (overlay != null || requireHybrid) &&
                    transparentOverlay != null && !ReferenceEquals(overlay, transparentOverlay) &&
                    transparentOverlay.Width == w && transparentOverlay.Height == h &&
                    gpuGround != null && gpuGround.Width == w && gpuGround.Height == h &&
                    gpuGround.PremultipliedAlpha && gpuGround.TryGetCurrentName(out groundName);
                if (hybrid)
                {
                    Gl.ActiveTexture(Gl.TEXTURE0);
                    Gl.BindTexture(Gl.TEXTURE_2D, groundName);
                    Gl.Enable(Gl.BLEND);
                    Gl.BlendFunc(Gl.ONE, Gl.ONE_MINUS_SRC_ALPHA);
                    Gl.UseProgram(_progOverlay);
                    Gl.Uniform1i(_locOverlayTex, 0);
                    Gl.Uniform1i(_locOverlayOrigin, gpuGround.BottomLeftOrigin ? 1 : 0);
                    Gl.BindVertexArray(_vao);
                    Gl.DrawArrays(Gl.TRIANGLES, 0, 3);
                    Gl.Uniform1i(_locOverlayOrigin, 0);
                    Gl.BindTexture(Gl.TEXTURE_2D, 0);
                    Gl.Disable(Gl.BLEND);
                    if (Gl.GetError() != 0)
                    {
                        // Discard any partial ground before drawing the full CPU fallback.
                        Gl.ClearColor(clearR, clearG, clearB, 1f);
                        Gl.Clear(Gl.COLOR_BUFFER_BIT);
                        hybrid = false;
                    }
                }
                if (requireHybrid && !hybrid) return false;
                Bitmap selectedOverlay = hybrid ? transparentOverlay : overlay;
                if (selectedOverlay != null)
                {
                    UploadOverlay(selectedOverlay);
                    if (diagnostic != null) diagnostic($"GL-UPLOAD size={_overlayW}x{_overlayH} error=0x{Gl.GetError():X}");
                    Gl.Enable(Gl.BLEND); Gl.BlendFunc(Gl.ONE, Gl.ONE_MINUS_SRC_ALPHA);          // 곱해진 알파(PArgb)
                    Gl.UseProgram(_progOverlay); Gl.Uniform1i(_locOverlayTex, 0);
                    Gl.Uniform1i(_locOverlayOrigin, 0);
                    Gl.BindVertexArray(_vao); Gl.DrawArrays(Gl.TRIANGLES, 0, 3);
                    Gl.Disable(Gl.BLEND);
                }
                if (requireHybrid && Gl.GetError() != 0) return false;
                if (scene)
                {
                    if (uiDraw == null || UiFailed || !TryPost(w, h, quality)) PresentScene(w, h);
                    if (Gl.GetError() != 0)
                    {
                        _sceneFailed = true;
                        ReleaseScene();
                        // Caller can display the CPU frame this time; next frame uses direct GL.
                        return false;
                    }
                }
                if (uiDraw != null && !UiFailed)           // 새 UI 창은 GDI 프레임 위에 GL 로 직접 그린다(창/툴팁/도크/토스트)
                {
                    try
                    {
                        if (_ui == null) _ui = new GlUiCanvas();
                        _ui.Begin(w, h);
                        try { uiDraw(_ui); } finally { _ui.End(); }
                    }
                    catch (Exception ex) { UiFailed = true; LastError = "GL UI: " + ex.Message; Console.Error.WriteLine("GL UI 를 쓸 수 없어 GDI 로 전환합니다: " + ex); }
                }
                if (diagnostic != null)
                {
                    Gl.GetIntegerv(0x8CA6, out int drawFbo);
                    diagnostic($"GL-BACK current={_ctx.DisplayCurrent} drawFbo={drawFbo} rgba={SampleBack(w,h)} error=0x{Gl.GetError():X}");
                }
                for (int i = 0; i < 32; i++)
                {
                    uint e = Gl.GetError();
                    if (e == 0) break;
                    if (_errors < 5) { _errors++; LastError = "GL 오류 0x" + e.ToString("X"); }
                }
            }
            finally { Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0); _ctx.EndDisplay(); }
            return true;
        }

        private GpuGroundRenderer _groundProbe;
        private MapScene _groundProbeOwner;

        // Diagnostic only: never present this texture or suppress CPU ground.
        internal string ProbeGround(MapScene map, ViewState view, bool first, float dx, float dy)
        {
            TryGround(map, view, first, dx, dy, out _, out string report, commitLod: false);
            return report;
        }

        internal bool TryGround(MapScene map, ViewState view, bool first, float dx, float dy, out GpuTextureHandle texture, out string report, bool commitLod = true)
        {
            texture = null;
            report = "no-context";
            if (_ctx == null) return false;
            _ctx.EnsureCurrent();
            if (!ReferenceEquals(_groundProbeOwner, map))
            {
                _groundProbe?.Dispose();
                _groundProbe = null;
                _groundProbeOwner = null;
            }
            if (_groundProbe == null)
            {
                var settings = GameViewer.Core.Config.EngineConfig.Current.Graphics;
                _groundProbe = new GpuGroundRenderer(
                    Math.Clamp(settings.GpuGroundCacheBudgetMiB, 64, 512) * 1048576L,
                    Math.Clamp(settings.GpuGroundUploadBudgetMiB, 4, 64) * 1048576L,
                    Math.Clamp(settings.GpuGroundMaxUploadsPerFrame, 1, 16));
            }
            _groundProbeOwner = map;
            string rejection = null;
            GpuGroundGfxAdapter adapter = null;
            bool ok;
            try
            {
                ok = _groundProbe.TryRender(view.Width, view.Height, target =>
                {
                    adapter = new GpuGroundGfxAdapter(target, dx, dy);
                    map.DrawGround(adapter, view, first);
                    rejection = adapter.Rejection;
                    return adapter.Accepted;
                }, out texture);
                if (ok && commitLod) adapter?.CommitLodChanges();
            }
            finally { adapter?.Dispose(); }
            report = $"accepted={ok} drawn={_groundProbe.Drawn} deferred={_groundProbe.Deferred} reason={rejection ?? "-"} {_groundProbe.CacheReport}";
            return ok;
        }

        public void Dispose()
        {
            if (_ctx == null) return;
            if (ReferenceEquals(_shareSource, _ctx)) _shareSource = null;
            try
            {
                _ctx.EnsureCurrent();
                try { _groundProbe?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _groundProbe = null; _groundProbeOwner = null; }
                if (_ui != null) { _ui.Dispose(); _ui = null; }
                ReleaseScene();
                if (_postProgram != 0) { Gl.DeleteProgram(_postProgram); _postProgram = 0; }
                Gl.DeleteTex(_texGround); Gl.DeleteTex(_texOverlay); Gl.DeleteVao(_vao);
                _groundOwner = null; _groundW = _groundH = 0;
                if (_progGround != 0) Gl.DeleteProgram(_progGround); if (_progOverlay != 0) Gl.DeleteProgram(_progOverlay);
            }
            catch (Exception) { }
            _ctx.Dispose(); _ctx = null;
        }
    }
}
