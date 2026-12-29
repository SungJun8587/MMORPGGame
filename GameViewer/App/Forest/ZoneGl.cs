//***************************************************************************
// ZoneGl.cs : 게임 창(컨트롤)에 OpenGL 로 직접 그린다.
//   1) 지면: ZoneGroundTex(위에서 본 바닥 그림)를 원근 카메라(ZoneCamera)가 보는 지면 사각형에 입힌다.
//   2) 겹쳐 그리기: GDI+ 로 그린 한 프레임(스프라이트/이펙트/HUD/창, 투명 배경, 곱해진 알파)을 텍스처로 올려 그 위에 합성한다.
//   예전처럼 GL 을 숨은 FBO 에 그리고 glReadPixels 로 가져오는 비용이 없다. 올리는 것은 GDI 프레임 한 장뿐이다.
//   UI 스레드에서만 부른다. 만들기에 성공하기 전에는 창의 픽셀 포맷을 건드리지 않는다(실패해도 GDI 로 계속할 수 있게).
//***************************************************************************
using System;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text;
using GameViewer.App.Render;
using Core.Ui;
using Core.Gfx;
using GameViewer.Core.Config;
using GameViewer.Core.Logic;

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
        // Lanes: world, minimap, top HUD, bottom HUD, shared actor, overlay PBO,
        // shared compositor. All state is per ZoneGl/context generation.
        private readonly GpuFeatureHealth[] _health = { new(), new(), new(), new(), new(), new(), new() };
        private readonly GpuCostTrial[] _cost = { new(), new(), new(), new(), new() };
        private int _trialWidth, _trialHeight;
        internal bool WantsCostTrial(int lane) => lane >= 0 && lane < _cost.Length && Requested(lane);
        internal bool CanMeasureCost(int lane) => _cost[lane].CanMeasure(HealthNow);
        internal bool PreferCostGpu(int lane) => _cost[lane].TryGpu(HealthNow);
        internal void RecordCost(int lane, bool gpu, double ms) => _cost[lane].Record(HealthNow, gpu, ms);
        internal string CostReport => string.Join(" ", System.Linq.Enumerable.Select(
            System.Linq.Enumerable.Range(0, _cost.Length), i => HealthNames[i] + "[" + _cost[i].Report(HealthNow) + "]"));
        private static readonly string[] HealthNames = { "world", "minimap", "hudTop", "hudBottom", "actor", "overlayPbo", "compositor" };
        private static readonly int[] TrialDelayMs = { 0, 4000, 6000, 8000, 2000, 10000, 0 };
        private GpuCapabilities _capabilities;
        private long _optionalSince = -1, _nextHealthReport, _lastFenceProblems;
        private bool _optionalPlaying, _compositorDirty;
        private double _cpuOverlayMs;
        private int _cpuOverlaySamples;
        private static long HealthNow => Environment.TickCount64;
        private readonly bool[] _requested = CaptureRequested();
        private static bool[] CaptureRequested()
        {
            var g = EngineConfig.Current.Graphics;
            return new[]
            {
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuWorldObjectRuns), g.EnableGpuWorldObjectRuns),
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuMiniMapLayer), g.EnableGpuMiniMapLayer),
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuHudStaticLayer), g.EnableGpuHudStaticLayer),
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuHudStaticLayer), g.EnableGpuHudStaticLayer),
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableGpuDirectActorComposition), g.EnableGpuDirectActorComposition) &&
                    EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableSharedRenderContexts), g.EnableSharedRenderContexts),
                EngineConfig.GpuFeatureRequested(nameof(GraphicsSettings.EnableOverlayPboUpload), g.EnableOverlayPboUpload),
                true
            };
        }
        private bool Requested(int lane) => _requested[lane];
        internal string CapabilityReport => _capabilities == null ? "unavailable" : _capabilities.ToString();
        internal bool CanUseOptional(int lane, int width, int height)
        {
            if (lane < 0 || lane > 5 || !_optionalPlaying || _ctx == null || !_ctx.IsCreated ||
                _capabilities == null || _capabilities.Generation != _ctx.ContextGeneration ||
                !_capabilities.Fits(width, height) || !Requested(lane)) return false;
            long now = HealthNow;
            if (now - _optionalSince < TrialDelayMs[lane] || !_health[lane].CanTry(now)) return false;
            if (lane == 5) return _capabilities.UnpackPbo;
            if (!_capabilities.Framebuffer || _compositorDirty || !_health[6].CanTry(now)) return false;
            if (lane == 4) return MonsterGl.DirectActorPresentationAvailable && _capabilities.Fence && MonsterGl.SharesZone(_ctx);
            return !_layers[lane].Failed;
        }

        internal void RecordOptional(int lane, double elapsed, bool accepted)
        {
            _health[lane].Record(HealthNow, elapsed, accepted, 4.0);
        }

        private void Fault(int lane, string reason)
        {
            _health[lane].Fault(HealthNow);
            LandscapeDiagnostics.Write("RP60 GPU-FAULT " + HealthNames[lane] + " " + reason +
                " " + _health[lane].Report(HealthNow));
        }

        // Previous frame is no longer borrowed on entry. Resource cleanup is
        // deliberately deferred here; never destroy a committed prefix mid-frame.
        internal void BeginOptionalFrame(bool playing, int width, int height, Action<string> log)
        {
            _optionalPlaying = playing;
            if (!playing) { _optionalSince = -1; return; }
            long now = HealthNow;
            if (_optionalSince < 0 || width != _trialWidth || height != _trialHeight)
            {
                foreach (var trial in _cost) trial.Reset();
                _trialWidth = width; _trialHeight = height;
                _optionalSince = now;
                _lastFenceProblems = SharedActorFence.Unavailable + SharedActorFence.AcquireFailures + SharedActorFence.RecoveryFinishes;
            }
            long fenceProblems = SharedActorFence.Unavailable + SharedActorFence.AcquireFailures + SharedActorFence.RecoveryFinishes;
            if (fenceProblems > _lastFenceProblems) Fault(4, "producer/consumer fence unavailable or recovered");
            _lastFenceProblems = fenceProblems;

            if (_compositorDirty && _health[6].CanTry(now))
            {
                try
                {
                    _ctx.EnsureCurrent();
                    _worldRunAlternate?.Dispose(); _worldRunAlternate = null;
                    _worldRunPass?.Dispose(); _worldRunPass = null; _lastPrimaryOutput = null;
                    _compositorDirty = false;
                }
                catch (Exception ex) { Fault(6, "compositor reset: " + ex.Message); }
            }
            if (_worldOther.Failed && _health[0].CanTry(now))
            {
                try { _ctx.EnsureCurrent(); _worldOther.Dispose(); _worldOther.Failed = false; }
                catch (Exception ex) { Fault(0, "alternate world cache reset: " + ex.Message); }
            }
            for (int i = 0; i < _layers.Length; i++)
                if (_layers[i].Failed && _health[i].CanTry(now))
                {
                    try { _ctx.EnsureCurrent(); _layers[i].Dispose(); _layers[i].Failed = false; }
                    catch (Exception ex) { Fault(i, "layer reset: " + ex.Message); }
                }

            if (log != null && now >= _nextHealthReport)
            {
                _nextHealthReport = now + 5000;
                var report = new StringBuilder("RP60 GPU-HEALTH caps=").Append(CapabilityReport)
                    .Append(" shared=").Append(MonsterGl.SharesZone(_ctx));
                for (int i = 0; i < _health.Length; i++)
                    report.Append(' ').Append(HealthNames[i]).Append("[requested=").Append(Requested(i))
                        .Append(",eligible=").Append(i == 6 ? !_compositorDirty && _health[i].CanTry(now) : CanUseOptional(i, width, height))
                        .Append(',').Append(_health[i].Report(now)).Append(']');
                log(report.ToString());
                log("RP69 GPU-COST " + CostReport);
            }
        }

        private GlContext _ctx;
        private static GlContext _shareSource;
        internal static GlContext ShareSource => _shareSource != null && _shareSource.IsCreated ? _shareSource : null;
        private uint _progGround, _progOverlay, _vao, _texGround, _texOverlay;
        private uint _texOverlaySecond;
        private int _overlaySecondW, _overlaySecondH, _overlaySlot = -1;
        private bool _overlayRingFailed;
        private long _nextPresentReport, _nextSlowPresentReport;
        private long _presentSamples;
        private double _presentTotalMs, _presentPeakMs, _presentEndTotalMs, _presentEndPeakMs;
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
        private int _uiWarmPasses;
        internal int UiWarmPasses => _uiWarmPasses;
        internal bool NeedsUiWarmup => !UiFailed && _uiWarmPasses < 8;
        private void WarmUiOnLoader(int w, int h, Action<IUiCanvas> draw, Action<string> performance)
        {
            if (draw == null || !NeedsUiWarmup) return;
            long start = Stopwatch.GetTimestamp();
            ++_uiWarmPasses;
            try
            {
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                Gl.Viewport(0, 0, w, h);
                _ui ??= new GlUiCanvas();
                _ui.Begin(w, h);
                try { if (_uiWarmPasses > 1) draw(_ui); } finally { _ui.End(); }
                // The ordinary loading clear immediately overwrites these back-buffer pixels.
                if (Gl.GetError() != 0) throw new InvalidOperationException("GL UI warmup error");
            }
            catch (Exception ex)
            {
                UiFailed = true; LastError = "GL UI warmup: " + ex.Message;
                System.Diagnostics.Trace.WriteLine(LastError);
            }
            performance?.Invoke(FormattableString.Invariant($"RP68 UI-WARM pass={_uiWarmPasses} ok={!UiFailed} ms={(Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency:F2}"));
        }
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
                z._capabilities = GpuCapabilities.Inspect(z._ctx);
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

        private static void ConfigureOverlayTexture(uint texture)
        {
            Gl.BindTexture(Gl.TEXTURE_2D, texture);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
            Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
        }

        private void DisableOverlayRing()
        {
            _overlayRingFailed = true;
            if (_texOverlaySecond != 0) Gl.DeleteTex(_texOverlaySecond);
            _texOverlaySecond = 0; _overlaySecondW = _overlaySecondH = 0;
            _overlaySlot = 0;
        }

        private OverlayUploadRing _overlayPbo;
        private long _retiredPboUploads, _retiredPboBusy, _retiredPboFailures, _retiredPboAllocations;
        private void UploadOverlayPixels(Bitmap frame, BitmapData data, IntPtr pixels, bool allocate, bool optional)
        {
            long start = Stopwatch.GetTimestamp();
            bool attempted = optional && data.Stride == frame.Width * 4 && CanUseOptional(5, frame.Width, frame.Height);
            if (attempted)
            {
                // Do not mistake an earlier draw error for a PBO failure and
                // then present a partially invalid frame as successful.
                if (Gl.GetError() != 0) throw new InvalidOperationException("GL error before optional overlay upload");
                bool ok = false, hardFault = false;
                try
                {
                    _overlayPbo ??= new OverlayUploadRing();
                    ok = _overlayPbo.TryUpload(frame.Width, frame.Height, pixels, allocate);
                    hardFault = _overlayPbo.Disabled;
                }
                catch (Exception ex) { hardFault = true; LandscapeDiagnostics.Write("RP59 PBO exception: " + ex.Message); }
                double elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                // CPU submission cost comparison, not GPU completion timing.
                double limit = _cpuOverlaySamples >= 8 ? Math.Max(2.0, _cpuOverlayMs * 1.5 + .5) : 4.0;
                if (hardFault)
                {
                    Fault(5, "unpack PBO failed; CPU upload");
                    if (_overlayPbo != null)
                    {
                        _retiredPboUploads += _overlayPbo.Uploads; _retiredPboBusy += _overlayPbo.Busy;
                        _retiredPboFailures += _overlayPbo.Failures; _retiredPboAllocations += _overlayPbo.Allocations;
                    }
                    try { _overlayPbo?.Dispose(); } catch (Exception ex) { LandscapeDiagnostics.Write("RP59 PBO cleanup: " + ex.Message); }
                    finally { _overlayPbo = null; }
                }
                _health[5].Record(HealthNow, elapsed, ok, limit);
                if (ok) return;
            }
            // Busy/unsupported/failed PBO must never leave an unpack buffer
            // bound when a CPU pointer is passed to OpenGL.
            Gl.BindBuffer(0x88ECu, 0);
            start = Stopwatch.GetTimestamp();
            if (allocate)
                Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, frame.Width, frame.Height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, pixels);
            else Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, frame.Width, frame.Height, Gl.BGRA, Gl.UNSIGNED_BYTE, pixels);
            if (optional && !allocate)
            {
                double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                _cpuOverlayMs = _cpuOverlaySamples == 0 ? ms : _cpuOverlayMs * .875 + ms * .125;
                _cpuOverlaySamples = Math.Min(1000, _cpuOverlaySamples + 1);
            }
        }

        private void UploadOverlay(Bitmap frame, bool optional)
        {
            Gl.ActiveTexture(Gl.TEXTURE0);
            // A second native-size texture reduces immediate write-after-read
            // contention. Keep memory bounded; no fence waits or glFinish.
            bool ring = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableOverlayTextureRing &&
                !_overlayRingFailed && (long)frame.Width * frame.Height * 4 <= 16L * 1024 * 1024;
            if (!ring && _texOverlaySecond != 0)
            {
                Gl.DeleteTex(_texOverlaySecond);
                _texOverlaySecond = 0; _overlaySecondW = _overlaySecondH = 0;
            }
            int slot = GameViewer.Core.Logic.RenderWorkPolicy.NextOverlaySlot(_overlaySlot, ring);
            if (slot == 1 && _texOverlaySecond == 0)
            {
                _texOverlaySecond = Gl.GenTexture();
                if (_texOverlaySecond != 0) ConfigureOverlayTexture(_texOverlaySecond);
                uint error = Gl.GetError();
                if (_texOverlaySecond == 0 || error != 0)
                { DisableOverlayRing(); slot = 0; }
            }
            _overlaySlot = slot;
            Gl.BindTexture(Gl.TEXTURE_2D, slot == 1 ? _texOverlaySecond : _texOverlay);
            Gl.BindBuffer(0x88EC, 0); // PIXEL_UNPACK_BUFFER
            Gl.PixelStorei(0x0CF2, 0); Gl.PixelStorei(0x0CF3, 0); Gl.PixelStorei(0x0CF4, 0);
            BitmapData bd; IntPtr p = Lock(frame, PixelFormat.Format32bppPArgb, out bd);
            try
            {
                Gl.PixelStorei(Gl.UNPACK_ALIGNMENT, 4);
                // The optional slot may fail allocation on low-memory drivers.
                // Fall directly back to the original full-resolution slot.
                if (slot == 1)
                {
                    if (frame.Width != _overlaySecondW || frame.Height != _overlaySecondH)
                    {
                        UploadOverlayPixels(frame, bd, p, true, optional);
                        if (Gl.GetError() == 0)
                        { _overlaySecondW = frame.Width; _overlaySecondH = frame.Height; return; }
                        DisableOverlayRing();
                        Gl.BindTexture(Gl.TEXTURE_2D, _texOverlay);
                    }
                    else
                    {
                        UploadOverlayPixels(frame, bd, p, false, optional);
                        if (Gl.GetError() == 0) return;
                        DisableOverlayRing();
                        Gl.BindTexture(Gl.TEXTURE_2D, _texOverlay);
                    }
                }
                if (frame.Width != _overlayW || frame.Height != _overlayH)
                {
                    UploadOverlayPixels(frame, bd, p, true, optional);
                    if (Gl.GetError() != 0) throw new InvalidOperationException("Primary overlay allocation failed");
                    _overlayW = frame.Width; _overlayH = frame.Height;
                }
                else
                {
                    UploadOverlayPixels(frame, bd, p, false, optional);
                    if (Gl.GetError() != 0) throw new InvalidOperationException("Primary overlay update failed");
                }
            }
            finally { frame.UnlockBits(bd); }
        }

        private static double PresentLap(ref long stamp)
        {
            if (stamp == 0) return 0;
            long now = Stopwatch.GetTimestamp();
            double ms = (now - stamp) * 1000.0 / Stopwatch.Frequency;
            stamp = now;
            return ms;
        }

        private void ReportPresent(Action<string> log, bool success, bool scene, bool hybrid,
            double context, double setup, double ground, double upload, double overlay,
            double post, double ui, double diagnostics, double tail, double end, double total)
        {
            ++_presentSamples;
            _presentTotalMs += total; _presentPeakMs = Math.Max(_presentPeakMs, total);
            _presentEndTotalMs += end; _presentEndPeakMs = Math.Max(_presentEndPeakMs, end);
            long now = Environment.TickCount64;
            bool periodic = now >= _nextPresentReport;
            bool slow = total >= 25 && (now >= _nextSlowPresentReport || total >= 100);
            if (!periodic && !slow && success) return;
            if (slow) _nextSlowPresentReport = now + 250;
            log(FormattableString.Invariant($"RP13 PRESENT ok={success} scene={scene} hybrid={hybrid} slot={_overlaySlot} ring={_texOverlaySecond != 0 && !_overlayRingFailed} pboUploads={_retiredPboUploads + (_overlayPbo?.Uploads ?? 0)} pboBusy={_retiredPboBusy + (_overlayPbo?.Busy ?? 0)} pboFailures={_retiredPboFailures + (_overlayPbo?.Failures ?? 0)} pboAllocations={_retiredPboAllocations + (_overlayPbo?.Allocations ?? 0)} overlayBytes={(long)_overlayW * _overlayH * 4 + (long)_overlaySecondW * _overlaySecondH * 4} totalMs={total:F2} contextMs={context:F2} setupMs={setup:F2} groundMs={ground:F2} overlayUploadMs={upload:F2} overlayDrawMs={overlay:F2} postMs={post:F2} uiMs={ui:F2} probeMs={diagnostics:F2} tailMs={tail:F2} displayEndMs={end:F2}"));
            if (!periodic) return;
            log(FormattableString.Invariant($"RP13 PRESENT-SUMMARY samples={_presentSamples} avgMs={_presentTotalMs / _presentSamples:F2} peakMs={_presentPeakMs:F2} displayEndAvgMs={_presentEndTotalMs / _presentSamples:F2} displayEndPeakMs={_presentEndPeakMs:F2}"));
            if (_ui != null)
                log($"RP41 UI-CACHE count={_ui.RasterCacheCount} bytes={_ui.RasterCacheBytes} hits={_ui.RasterCacheHits} misses={_ui.RasterCacheMisses} evictions={_ui.RasterCacheEvictions} scratchHits={_ui.RasterScratchHits}");
            _nextPresentReport = now + 5000;
            _presentSamples = 0; _presentTotalMs = _presentPeakMs = _presentEndTotalMs = _presentEndPeakMs = 0;
        }

        /// <summary>
        /// 한 프레임을 창에 올린다. cam/ground 가 있으면 지면을 원근으로 그리고(없으면 검은 바탕), 그 위에 overlay(PArgb 프레임)를 합성한다.
        /// 이미 그린 프레임이 있고 clear 색은 지면 밖(멀리)이 비칠 때의 색이다.
        /// </summary>
        public bool Present(int w, int h, ZoneCamera cam, ZoneGroundTex ground, Bitmap overlay, float clearR, float clearG, float clearB, Action<IUiCanvas> uiDraw = null, int quality = 2, Action<string> diagnostic = null,
            GpuTextureHandle gpuGround = null, Bitmap transparentOverlay = null, Action<string> performance = null, Action<IUiCanvas> warmUiDraw = null)
        {
            long start = performance != null ? Stopwatch.GetTimestamp() : 0, stamp = start;
            if (w <= 0 || h <= 0 || _ctx == null || !_ctx.BeginDisplay()) return false;
            double contextMs = PresentLap(ref stamp), setupMs = 0, groundMs = 0, uploadMs = 0,
                overlayMs = 0, postMs = 0, uiMs = 0, probeMs = 0, tailMs = 0, endMs = 0;
            bool scene = false, hybrid = false, success = false, ended = false;
            try
            {
                if (!_swapSet) { _swapSet = true; _ctx.SetSwapInterval(1); }                     // 수직 동기화(확장이 없으면 무시)
                Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                WarmUiOnLoader(w, h, warmUiDraw, performance);
                scene = BeginScene(w, h, quality);
                if (diagnostic != null) diagnostic($"GL-BEGIN current={_ctx.DisplayCurrent} scene={scene} size={w}x{h} error=0x{Gl.GetError():X}");
                Gl.Viewport(0, 0, w, h);
                Gl.Disable(Gl.SCISSOR_TEST);
                Gl.Disable(Gl.DEPTH_TEST); Gl.Disable(Gl.CULL_FACE); Gl.Disable(Gl.BLEND);
                Gl.ClearColor(clearR, clearG, clearB, 1f); Gl.Clear(Gl.COLOR_BUFFER_BIT);
                setupMs = PresentLap(ref stamp);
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
                hybrid = cam == null && ground == null && (overlay != null || requireHybrid) &&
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
                groundMs = PresentLap(ref stamp);
                if (requireHybrid && !hybrid) return false;
                Bitmap selectedOverlay = hybrid ? transparentOverlay : overlay;
                if (selectedOverlay != null)
                {
                    UploadOverlay(selectedOverlay, hybrid);
                    uploadMs = PresentLap(ref stamp);
                    if (diagnostic != null) diagnostic($"GL-UPLOAD size={selectedOverlay.Width}x{selectedOverlay.Height} error=0x{Gl.GetError():X}");
                    Gl.Enable(Gl.BLEND); Gl.BlendFunc(Gl.ONE, Gl.ONE_MINUS_SRC_ALPHA);          // 곱해진 알파(PArgb)
                    Gl.UseProgram(_progOverlay); Gl.Uniform1i(_locOverlayTex, 0);
                    Gl.Uniform1i(_locOverlayOrigin, 0);
                    Gl.BindVertexArray(_vao); Gl.DrawArrays(Gl.TRIANGLES, 0, 3);
                    Gl.Disable(Gl.BLEND);
                }
                overlayMs = PresentLap(ref stamp);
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
                postMs = PresentLap(ref stamp);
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
                uiMs = PresentLap(ref stamp);
                if (diagnostic != null)
                {
                    Gl.GetIntegerv(0x8CA6, out int drawFbo);
                    diagnostic($"GL-BACK current={_ctx.DisplayCurrent} drawFbo={drawFbo} rgba={SampleBack(w,h)} error=0x{Gl.GetError():X}");
                }
                probeMs = PresentLap(ref stamp);
                for (int i = 0; i < 32; i++)
                {
                    uint e = Gl.GetError();
                    if (e == 0) break;
                    if (_errors < 5) { _errors++; LastError = "GL 오류 0x" + e.ToString("X"); }
                }
                success = true;
            }
            finally
            {
                tailMs = PresentLap(ref stamp);
                try
                {
                    Gl.BindFramebuffer(Gl.FRAMEBUFFER, 0);
                    _ctx.EndDisplay(); // includes the underlying display submission/swap
                    ended = true;
                }
                finally
                {
                    endMs = PresentLap(ref stamp);
                    if (performance != null)
                    {
                        double total = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                        ReportPresent(performance, success && ended, scene, hybrid, contextMs, setupMs,
                            groundMs, uploadMs, overlayMs, postMs, uiMs, probeMs, tailMs, endMs, total);
                    }
                }
            }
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

        internal void ResetGroundAfterFailure()
        {
            if (_ctx == null) throw new InvalidOperationException("Zone context unavailable");
            _ctx.EnsureCurrent();
            _groundProbe?.Dispose();
            _groundProbe = null; _groundProbeOwner = null;
        }

        internal bool TryGround(MapScene map, ViewState view, bool first, float dx, float dy, out GpuTextureHandle texture, out string report, bool commitLod = true, bool warming = false, bool boostUploads = false)
        {
            texture = null;
            report = "no-context";
            if (_ctx == null) return false;
            _ctx.EnsureCurrent();
            if (warming && _ui == null && !UiFailed && GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableGlUi)
            {
                try { _ui = new GlUiCanvas(); }
                catch (Exception ex) {
                    UiFailed = true;
                    LastError = "GL UI warmup: " + ex.Message;
                    System.Diagnostics.Trace.WriteLine(LastError);
                }
            }
            if (!ReferenceEquals(_groundProbeOwner, map))
            {
                // Map-owned layers cannot retain disposed map/minimap sources.
                for (int lane = 0; lane < 2; ++lane)
                {
                    try { _layers[lane].Dispose(); if (lane == 0) _worldOther.Dispose(); }
                    catch (Exception ex)
                    {
                        _layers[lane].Failed = true;
                        Fault(lane, "map layer reset: " + ex.Message);
                    }
                }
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
            bool replay = false, boostApplied = false;
            int recoveryUploads = 0;
            long started = Stopwatch.GetTimestamp();
            try
            {
                ok = _groundProbe.TryRender(view.Width, view.Height, target =>
                {
                    adapter = new GpuGroundGfxAdapter(target, dx, dy);
                    map.DrawGround(adapter, view, first);
                    rejection = adapter.Rejection;
                    return adapter.Accepted;
                }, out texture, warming, commitLod && GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableGpuGroundChunkRecovery, boostUploads);
                boostApplied = _groundProbe.LastRequiredBoost;
                recoveryUploads = _groundProbe.LastRequiredUploaded;
                // A replay is a new cleared offscreen transaction, not a partial
                // repair. No second upload drain or CPU hybrid raster budget.
                if (!ok && RenderWorkPolicy.CanReplayGround(
                    boostUploads && !warming && commitLod, map.GroundPrepared,
                    rejection == "texture deferred", _groundProbe.LastPassGlError,
                    recoveryUploads, _groundProbe.LastRequiredPending,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds))
                {
                    replay = true;
                    adapter?.Dispose();
                    adapter = null;
                    rejection = null;
                    ok = _groundProbe.TryRender(view.Width, view.Height, target =>
                    {
                        adapter = new GpuGroundGfxAdapter(target, dx, dy);
                        map.DrawGround(adapter, view, first, reusePreparation: true);
                        rejection = adapter.Rejection;
                        return adapter.Accepted;
                    }, out texture, drainUploads: false);
                }
                if (ok && commitLod) adapter?.CommitLodChanges();
            }
            finally { adapter?.Dispose(); }
            report = $"accepted={ok} drawn={_groundProbe.Drawn} deferred={_groundProbe.Deferred} reason={rejection ?? (ok ? "-" : "framebuffer-or-gl-rejected")} recoveryBoostApplied={(boostApplied ? 1 : 0)} recoveryRequiredUploaded={recoveryUploads} recoveryReplay={(replay ? 1 : 0)} recoveryReplayAccepted={(replay && ok ? 1 : 0)} {_groundProbe.CacheReport}";
            return ok;
        }

        internal bool TryDirectActor(GpuTextureHandle ground, Bitmap prefix, uint actor, int cell,
            RectangleF destination, ActorGpuStyle style, out GpuTextureHandle result)
        {
            result = null;
            if (_ctx == null || !MonsterGl.SharesZone(_ctx) ||
                ground == null || prefix == null || actor == 0 ||
                !style.Matches(destination, cell))
                return false;
            try
            {
                _ctx.EnsureCurrent();
                if (!CanUseOptional(4, prefix.Width, prefix.Height) ||
                    ground.Width != prefix.Width || ground.Height != prefix.Height ||
                    !ground.PremultipliedAlpha || !ground.TryGetCurrentName(out uint groundName)) return false;
                if (!Gl.IsTexture(actor)) { Fault(4, "actor texture not visible in consumer context"); return false; }
                if (!SharedActorFence.TryAcquire(_ctx, () => _ctx.EnsureCurrent())) return false;
                bool ok;
                try { ok = ComposeWorld(ground, prefix, pass =>
                {
                    var screen = new RectangleF(0, 0, prefix.Width, prefix.Height);
                    pass.DrawExternal(groundName, screen, ground.BottomLeftOrigin);
                    UploadOverlay(prefix, true);
                    if (Gl.GetError() != 0) return false;
                    pass.DrawExternal(_overlaySlot == 1 ? _texOverlaySecond : _texOverlay, screen, false);
                    float uv = cell / (float)MonsterGl.ResolveTextureSide;
                    pass.DrawExternalActor(actor, destination, new RectangleF(0, uv, uv, -uv), cell, style);
                    return true;
                }, out result); }
                finally {
                    // The producer may immediately reuse its resolve FBO even
                    // if this transaction threw after sampling it.
                    SharedActorFence.CompleteConsumer();
                }
                uint error = Gl.GetError();
                if (!ok || error != 0) { result = null; _compositorDirty = true; Fault(6, "actor output rejected"); }
                return ok && error == 0;
            }
            catch (Exception ex)
            {
                _compositorDirty = true;
                Fault(4, "actor composition: " + ex.Message);
                Fault(6, "actor compositor exception");
                return false;
            }
        }

        private CombatParticleBatch _combatParticles;
        private bool _combatParticlesFailed;
        internal bool CanUseCombatParticles(int width,int height) =>
            !_combatParticlesFailed && CanUseOptional(0,width,height);
        internal bool TryCombatParticles(GpuTextureHandle ground, Bitmap prefix,
            System.Collections.Generic.IReadOnlyList<CombatParticle> particles, float dx,float dy,out GpuTextureHandle result)
        {
            result = null;
            if (_ctx == null || ground == null || prefix == null || !CanUseCombatParticles(prefix.Width,prefix.Height) ||
                !CombatParticleBatch.Eligible(particles,dx,dy)) return false;
            try
            {
                _ctx.EnsureCurrent();
                if (ground.Width != prefix.Width || ground.Height != prefix.Height ||
                    !ground.PremultipliedAlpha || !ground.TryGetCurrentName(out uint groundName)) return false;
                _combatParticles ??= new CombatParticleBatch();
                bool ok = ComposeWorld(ground,prefix,pass =>
                {
                    var screen = new RectangleF(0,0,prefix.Width,prefix.Height);
                    pass.DrawExternal(groundName,screen,ground.BottomLeftOrigin);
                    UploadOverlay(prefix,true);
                    if (Gl.GetError()!=0) return false;
                    pass.DrawExternal(_overlaySlot==1 ? _texOverlaySecond : _texOverlay,screen,false);
                    _combatParticles.Draw(particles,prefix.Width,prefix.Height,dx,dy);
                    return true;
                },out result);
                if (!ok) { _combatParticlesFailed=true; _compositorDirty=true; Fault(6,"combat particle output rejected"); }
                return ok;
            }
            catch (Exception ex)
            {
                _combatParticlesFailed=true; _compositorDirty=true;
                Fault(6,"combat particles: "+ex.Message); return false;
            }
        }

        private GpuGroundRenderer _worldRunPass, _worldRunAlternate;
        private GpuTextureHandle _lastPrimaryOutput;
        private GpuGroundRenderer SelectWorldTarget(GpuTextureHandle input)
        {
            if (ReferenceEquals(input, _lastPrimaryOutput))
                return _worldRunAlternate ??= new GpuGroundRenderer(16L * 1048576, 8L * 1048576, 4);
            return _worldRunPass ??= new GpuGroundRenderer(64L * 1048576, 8L * 1048576, 4);
        }
        private bool ComposeWorld(GpuTextureHandle input, Bitmap prefix,
            Func<GpuGroundRenderer, bool> draw, out GpuTextureHandle result)
        {
            var pass = SelectWorldTarget(input);
            bool ok = pass.TryRender(prefix.Width, prefix.Height, _ => draw(pass), out result);
            if (ok)
            {
                _health[6].Record(HealthNow, 0, true, 4.0);
                if (ReferenceEquals(pass, _worldRunPass)) _lastPrimaryOutput = result;
            }
            return ok;
        }
        private readonly System.Collections.Generic.HashSet<Bitmap> _worldRunImages = new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        internal long WorldRunPreflightImages { get; private set; }
        internal long WorldRunPreflightMisses { get; private set; }
        internal double WorldRunPreflightMs { get; private set; }
        internal long StaticRunHits { get; private set; }
        internal long StaticRunBuilds { get; private set; }
        internal long StaticRunTranslatedHits { get; private set; }
        internal long StaticRunCroppedBuilds { get; private set; }

        // One bounded ordered world run plus independent mini-map/top/bottom HUD
        // layers. No run may cross an actor/order boundary. FBO textures are borrowed.
        private sealed class LayerCache : IDisposable
        {
            internal GpuGroundRenderer Pass;
            internal GpuTextureHandle Texture;
            internal readonly System.Collections.Generic.List<WorldGpuSprite> Key = new();
            internal readonly System.Collections.Generic.List<int> Versions = new();
            internal Rectangle Bounds;
            internal int Width, Height;
            internal float Dx, Dy;
            internal bool Failed;
            internal long LastUsed;
            internal void Invalidate() { Texture = null; Key.Clear(); Versions.Clear(); }
            public void Dispose() { Invalidate(); Pass?.Dispose(); Pass = null; }
        }
        private readonly LayerCache[] _layers = { new(), new(), new(), new() };
        private readonly LayerCache _worldOther = new();
        private long _worldCacheClock;
        private static bool SameRun(LayerCache c, System.Collections.Generic.IReadOnlyList<WorldGpuSprite> sprites)
        {
            if (c.Texture == null || c.Key.Count != sprites.Count) return false;
            for (int i = 0; i < sprites.Count; ++i)
                if (!ReferenceEquals(c.Key[i].Image, sprites[i].Image) ||
                    c.Versions[i] != GfxImages.Version(sprites[i].Image)) return false;
            return true;
        }

        private static bool SameRunGeometry(LayerCache c, System.Collections.Generic.IReadOnlyList<WorldGpuSprite> sprites,
            int width, int height, float dx, float dy)
        {
            if (c.Width != width || c.Height != height || !SameRun(c, sprites)) return false;
            float tx = sprites[0].Destination.X + dx - (c.Key[0].Destination.X + c.Dx);
            float ty = sprites[0].Destination.Y + dy - (c.Key[0].Destination.Y + c.Dy);
            if (!float.IsFinite(tx) || !float.IsFinite(ty) || tx != MathF.Round(tx) || ty != MathF.Round(ty)) return false;
            var viewport = new RectangleF(0, 0, width, height);
            for (int i = 0; i < sprites.Count; i++)
            {
                var prior = c.Key[i].Destination; prior.Offset(c.Dx, c.Dy);
                var next = sprites[i].Destination; next.Offset(dx, dy);
                var shifted = prior; shifted.Offset(tx, ty);
                if (shifted != next) return false;
                if (tx != 0 || ty != 0)
                {
                    prior.Inflate(1, 1); next.Inflate(1, 1);
                    if (!viewport.Contains(prior) || !viewport.Contains(next)) return false;
                }
            }
            return true;
        }

        internal bool TryPrepareWorldLayer(int width, int height,
            System.Collections.Generic.IReadOnlyList<WorldGpuSprite> sprites, float dx, float dy,
            bool warmOnly, int lane, out GpuTextureHandle layer, out RectangleF destination)
        {
            layer = null; destination = RectangleF.Empty;
            if (_ctx == null || lane < 0 || lane >= _layers.Length || !CanUseOptional(lane, width, height) ||
                sprites.Count == 0 || width <= 0 || height <= 0 ||
                (long)width * height > 4194304) return false;
            var cache = _layers[lane];
            if (lane == 0)
            {
                // First try the ordered image/version key. Exact geometry and clip
                // validation below still decides whether a translated hit is valid.
                bool primaryMatch = SameRunGeometry(cache, sprites, width, height, dx, dy);
                bool alternateMatch = !_worldOther.Failed && SameRunGeometry(_worldOther, sprites, width, height, dx, dy);
                if (!_worldOther.Failed && !primaryMatch && (alternateMatch ||
                    (cache.Texture != null && (_worldOther.Texture == null || _worldOther.LastUsed < cache.LastUsed))))
                    cache = _worldOther;
                cache.LastUsed = ++_worldCacheClock;
            }
            if (cache.Failed) return false;
            try
            {
                _ctx.EnsureCurrent();
                var viewport = new RectangleF(0, 0, width, height);
                bool match = !warmOnly && cache.Texture != null && cache.Width == width &&
                    cache.Height == height && cache.Key.Count == sprites.Count;
                float tx = 0, ty = 0;
                if (match)
                {
                    tx = sprites[0].Destination.X + dx - (cache.Key[0].Destination.X + cache.Dx);
                    ty = sprites[0].Destination.Y + dy - (cache.Key[0].Destination.Y + cache.Dy);
                    match = float.IsFinite(tx) && float.IsFinite(ty) && tx == MathF.Round(tx) && ty == MathF.Round(ty);
                }
                RectangleF union = RectangleF.Empty;
                for (int i = 0; i < sprites.Count; ++i)
                {
                    var rect = sprites[i].Destination; rect.Offset(dx, dy);
                    if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) ||
                        !float.IsFinite(rect.Right) || !float.IsFinite(rect.Bottom) ||
                        rect.Width <= 0 || rect.Height <= 0) return false;
                    // Auto world mode is exact-size/integer only. Explicit
                    // world opt-in retains its RP54 bilinear path.
                    bool exact = lane != 0 || !EngineConfig.Current.Graphics.EnableGpuWorldObjectRuns;
                    if (sprites[i].Image == null || (exact &&
                        (rect.X != MathF.Round(rect.X) || rect.Y != MathF.Round(rect.Y) ||
                         rect.Width != sprites[i].Image.Width || rect.Height != sprites[i].Image.Height))) return false;
                    union = i == 0 ? rect : RectangleF.Union(union, rect);
                    if (!match) continue;
                    var old = cache.Key[i].Destination; old.Offset(cache.Dx, cache.Dy);
                    var shifted = old; shifted.Offset(tx, ty);
                    match = ReferenceEquals(cache.Key[i].Image, sprites[i].Image) && shifted == rect &&
                        cache.Versions[i] == GfxImages.Version(sprites[i].Image);
                    if (tx != 0 || ty != 0)
                    {
                        old.Inflate(1, 1); rect.Inflate(1, 1);
                        match &= viewport.Contains(old) && viewport.Contains(rect);
                    }
                }
                if (match && cache.Texture.TryGetCurrentName(out _))
                {
                    ++StaticRunHits;
                    if (tx != 0 || ty != 0) ++StaticRunTranslatedHits;
                    layer = cache.Texture; destination = cache.Bounds;
                    destination.Offset(tx, ty);
                    return true;
                }
                // A speculative request must not overwrite the resident run.
                if (warmOnly && cache.Texture != null) return false;
                union.Inflate(1, 1);
                union = RectangleF.Intersect(viewport, union);
                if (union.Width <= 0 || union.Height <= 0) return false;
                var bounds = Rectangle.FromLTRB((int)MathF.Floor(union.Left), (int)MathF.Floor(union.Top),
                    (int)MathF.Ceiling(union.Right), (int)MathF.Ceiling(union.Bottom));
                cache.Invalidate();
                cache.Pass ??= new GpuGroundRenderer((lane == 0 ? 32L : 16L) * 1048576, 8L * 1048576, 4, true);
                bool invoked = false, resident = true;
                if (!cache.Pass.TryRender(bounds.Width, bounds.Height, target =>
                {
                    invoked = true;
                    long start = Stopwatch.GetTimestamp();
                    _worldRunImages.Clear();
                    try
                    {
                        foreach (var sprite in sprites)
                        {
                            if (!_worldRunImages.Add(sprite.Image)) continue;
                            ++WorldRunPreflightImages;
                            if (!cache.Pass.PrepareRequired(sprite.Image)) { ++WorldRunPreflightMisses; resident = false; }
                        }
                    }
                    finally
                    {
                        _worldRunImages.Clear();
                        WorldRunPreflightMs += (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                    }
                    return !warmOnly && resident && cache.Pass.DrawPreparedWorldSprites(sprites, dx - bounds.X, dy - bounds.Y);
                }, out layer))
                {
                    // No callback means target allocation failed; a resident
                    // non-warm pass must succeed. Cold texture misses are normal.
                    if (!invoked || (!warmOnly && resident))
                    {
                        cache.Failed = true;
                        Fault(lane, "layer FBO or resident draw rejected");
                    }
                    return false;
                }
                foreach (var sprite in sprites)
                {
                    cache.Key.Add(sprite); cache.Versions.Add(GfxImages.Version(sprite.Image));
                }
                cache.Dx = dx; cache.Dy = dy; cache.Width = width; cache.Height = height;
                cache.Bounds = bounds; cache.Texture = layer; destination = bounds;
                ++StaticRunBuilds;
                if (bounds.Width < width || bounds.Height < height) ++StaticRunCroppedBuilds;
                return true;
            }
            catch (Exception ex)
            {
                cache.Failed = true;
                Fault(lane, "layer prepare: " + ex.Message);
                return false;
            }
        }

        internal bool TryCompositePreparedLayer(GpuTextureHandle ground, Bitmap prefix,
            GpuTextureHandle layer, RectangleF destination, int lane, out GpuTextureHandle result)
        {
            result = null;
            if (_ctx == null || ground == null || prefix == null || layer == null || !CanUseOptional(lane, prefix.Width, prefix.Height)) return false;
            try
            {
                _ctx.EnsureCurrent();
                if (ground.Width != prefix.Width || ground.Height != prefix.Height ||
                    !ground.PremultipliedAlpha || !ground.TryGetCurrentName(out uint groundName) ||
                    !layer.TryGetCurrentName(out uint layerName)) return false;
                bool ok = ComposeWorld(ground, prefix, pass =>
                {
                    var screen = new RectangleF(0, 0, prefix.Width, prefix.Height);
                    pass.DrawExternal(groundName, screen, ground.BottomLeftOrigin);
                    UploadOverlay(prefix, true);
                    if (Gl.GetError() != 0) return false;
                    pass.DrawExternal(_overlaySlot == 1 ? _texOverlaySecond : _texOverlay, screen, false);
                    pass.DrawExternal(layerName, destination, layer.BottomLeftOrigin);
                    return true;
                }, out result);
                if (!ok) { _compositorDirty = true; Fault(6, "layer output rejected"); }
                return ok;
            }
            catch (Exception ex)
            {
                _compositorDirty = true;
                Fault(lane, "layer composition: " + ex.Message);
                Fault(6, "layer compositor exception");
                return false;
            }
        }

        public void Dispose()
        {
            if (_ctx == null) return;
            if (ReferenceEquals(_shareSource, _ctx)) _shareSource = null;
            try
            {
                _ctx.EnsureCurrent();
                try { _combatParticles?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _combatParticles=null; }
                try { _overlayPbo?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _overlayPbo = null; }
                try { _worldOther.Dispose(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
                foreach (var layer in _layers)
                    try { layer.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); }
                try { _worldRunAlternate?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _worldRunAlternate = null; _lastPrimaryOutput = null; }
                try { _worldRunPass?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _worldRunPass = null; }
                try { _groundProbe?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine(ex); } finally { _groundProbe = null; _groundProbeOwner = null; }
                if (_ui != null) { _ui.Dispose(); _ui = null; }
                ReleaseScene();
                if (_postProgram != 0) { Gl.DeleteProgram(_postProgram); _postProgram = 0; }
                Gl.DeleteTex(_texGround); Gl.DeleteTex(_texOverlay); Gl.DeleteTex(_texOverlaySecond); Gl.DeleteVao(_vao);
                _groundOwner = null; _groundW = _groundH = 0;
                if (_progGround != 0) Gl.DeleteProgram(_progGround); if (_progOverlay != 0) Gl.DeleteProgram(_progOverlay);
            }
            catch (Exception) { }
            _ctx.Dispose(); _ctx = null;
        }
    }
}
