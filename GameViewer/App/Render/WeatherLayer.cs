//***************************************************************************
// WeatherLayer.cs : 날씨와 낮밤. 비(깊이가 다른 세 겹 빗줄기, 튀는 물방울, 바닥 안개), 눈(세 겹 눈송이, 눈보라), 모래바람, 안개, 번개(하늘 번쩍임 + 갈라지는 번개 줄기),
//                   해질녘/밤 색조(하늘에서 땅으로 번지는 그라데이션)와 가장자리 어두움.
// 값은 Core 의 WeatherRules 가 정하고 여기서는 그리기만 한다. 전부 시간의 함수라 상태가 없고 프레임마다 메모리를 잡지 않는다.
// 화면 좌표로 HUD 보다 아래에 그린다(HUD 가독성은 그대로).
//***************************************************************************
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using GameViewer.Core.Logic;
using GameViewer.Core.World;

namespace GameViewer.App.Render
{
    public sealed class WeatherLayer : IDisposable
    {
        private readonly Resources _res;
        public WeatherLayer(Resources res) { _res = res; }

        public WeatherState Last;
        private readonly PointF[] _lightningPoints = new PointF[11];
        private readonly PointF[] _lightningBranch = new PointF[5];

        private static float Sin(double x) { return (float)Math.Sin(x); }
        private static int A(float a) { return Resources.Clamp((int)a); }
        // UC08CD22: weather particles reuse stable, deterministic noise samples.
        // Only the original Hash(i,s) path is cached; time/zone-dependent hashes
        // (lightning and rain splash cycle) are intentionally not cached.
        private const int NoiseCacheSize = 384;
        private static readonly float[][] StableNoise = BuildStableNoise();
        private static float[][] BuildStableNoise()
        {
            var table = new float[37][];
            // Only channels used by the weather particle loops are initialized.
            int[] channels = { 1, 2, 3, 4, 5, 6, 11, 12, 21, 31, 32, 33, 34, 35, 36 };
            foreach (int channel in channels)
            {
                var values = new float[NoiseCacheSize];
                for (int i = 0; i < values.Length; ++i)
                    values[i] = Noise.Hash01(i, channel * 7 + 3, 0x5Bu);
                table[channel] = values;
            }
            return table;
        }
        private static float Hash(int i, int s)
        {
            return (uint)s < (uint)StableNoise.Length && (uint)i < NoiseCacheSize && StableNoise[s] != null
                ? StableNoise[s][i]
                : Noise.Hash01(i, s * 7 + 3, 0x5Bu);
        }
        // UC08CD23: Reuse gradient brushes for identical geometry and colors.
        // The original GfxBrush factory records the gradient line for alternate
        // IGfx backends, so keep using that factory on cache misses.
        private const int GradientSlots = 12;
        private readonly GradientEntry[] _gradients = new GradientEntry[GradientSlots];
        private uint _gradientNext;
        private int _gradientHits, _gradientMisses;

        private sealed class GradientEntry
        {
            public RectangleF Bounds;
            public int First, Second;
            public bool Horizontal;
            public LinearGradientBrush Brush;
        }

        private LinearGradientBrush Gradient(RectangleF bounds, Color first, Color second, bool horizontal)
        {
            int a = first.ToArgb(), b = second.ToArgb();
            for (int i = 0; i < _gradients.Length; i++)
            {
                GradientEntry entry = _gradients[i];
                if (entry != null && entry.First == a && entry.Second == b &&
                    entry.Horizontal == horizontal && entry.Bounds == bounds)
                {
                    _gradientHits++;
                    return entry.Brush;
                }
            }
            _gradientMisses++;
            int slot = (int)(_gradientNext++ % GradientSlots);
            _gradients[slot]?.Brush.Dispose();
            var brush = GfxBrush.Linear(bounds, first, second, horizontal ? 0f : 90f);
            _gradients[slot] = new GradientEntry
            {
                Bounds = bounds, First = a, Second = b,
                Horizontal = horizontal, Brush = brush
            };
            return brush;
        }

        private int _profileFrame;
        private static double ProfileMs(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        private static float Saturate(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        /// <summary>한 번에 그릴 입자 수의 기준(화질별).</summary>
        private static int Budget(GfxQuality q, int low, int med, int high) { return q == GfxQuality.High ? high : (q == GfxQuality.Medium ? med : low); }

        public void Draw(IGfx g, ViewState v, long now, MapKind kind, uint zone, bool screenFx)
        {
            Draw(g, v, now, kind, zone, screenFx, WeatherRules.At(kind, zone, now));
        }

        public void Draw(IGfx g, ViewState v, long now, MapKind kind, uint zone, bool screenFx, WeatherState w)
        {
            Last = w;
            if (!w.Any || v.Width <= 0 || v.Height <= 0)
            {
                ReleaseOverlayCaches();
                return;
            }
            int W = v.Width, H = v.Height;
            GfxQuality q = v.Settings.Quality;

            // Sample one frame per 128 draws; ordinary frames pay no Stopwatch cost.
            bool profile = (++_profileFrame & 127) == 0;
            long stamp = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            double timeMs = 0, fogMs = 0, dustMs = 0, rainMs = 0, snowMs = 0, lightningMs = 0, edgeMs = 0;

            // RP117: when no animated pass separates the time and edge layers,
            // composite them once in their original source-over order.
            float lt = screenFx ? WeatherRules.Lightning(w.Storm, zone, now) : 0f;
            float edge = Math.Max(Math.Max(w.Night * 0.75f, w.Rain * 0.5f + w.Storm * 0.3f), Math.Max(w.Dust * 0.6f, w.Snow * 0.3f));
            bool drawEdge = q != GfxQuality.Low && edge > 0.02f;
            Color tint = drawEdge
                ? (w.Dust > w.Rain && w.Dust > w.Night ? Color.FromArgb(70, 40, 12) : (w.Night >= w.Rain ? Color.FromArgb(2, 6, 28) : Color.FromArgb(8, 12, 22)))
                : Color.Empty;
            bool staticOnly = w.Fog <= .01f && w.Dust <= .01f && w.Rain <= .01f && w.Snow <= .01f && lt <= .01f;
            bool combined = staticOnly && drawEdge &&
                TryDrawClearOverlay(g, W, H, w, zone == 1, tint, edge * 82f);
            if (!combined)
            {
                // Do not retain a third full-resolution bitmap while animated
                // weather is active. A later clear interval can warm up again.
                if (!staticOnly || !drawEdge) _clearOverlay.Dispose();
                DrawCachedTime(g, W, H, w, zone == 1);
            }
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); timeMs = ProfileMs(t - stamp); stamp = t; }
            if (w.Fog > 0.01f) DrawFog(g, W, H, now, kind, w.Fog * (zone == 2 ? 0.48f : 0.75f));
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); fogMs = ProfileMs(t - stamp); stamp = t; }
            if (w.Dust > 0.01f) DrawDust(g, W, H, now, q, w.Dust * (zone == 2 ? 0.40f : 1f));
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); dustMs = ProfileMs(t - stamp); stamp = t; }
            if (w.Rain > 0.01f)
            {
                DrawOvercast(g, W, H, w.Rain, w.Storm);
                DrawRain(g, W, H, now, q, w.Rain, w.Storm);
            }
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); rainMs = ProfileMs(t - stamp); stamp = t; }
            if (w.Snow > 0.01f) DrawSnow(g, W, H, now, q, w.Snow);
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); snowMs = ProfileMs(t - stamp); stamp = t; }
            if (lt > 0.01f) DrawLightning(g, W, H, now, zone, lt);
            if (profile) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); lightningMs = ProfileMs(t - stamp); stamp = t; }

            // Preserve the existing weather edge vignette and its original quality gate.
            if (drawEdge && !combined)
                DrawCachedEdge(g, W, H, tint, edge * 82f);
            if (profile)
            {
                long t = System.Diagnostics.Stopwatch.GetTimestamp();
                edgeMs = ProfileMs(t - stamp);
                double totalMs = timeMs + fogMs + dustMs + rainMs + snowMs + lightningMs + edgeMs;
                LandscapeDiagnostics.Write(FormattableString.Invariant(
                    $"UC08CD22 WEATHER-PROFILE totalMs={totalMs:F2} timeMs={timeMs:F2} fogMs={fogMs:F2} dustMs={dustMs:F2} rainMs={rainMs:F2} snowMs={snowMs:F2} lightningMs={lightningMs:F2} edgeMs={edgeMs:F2} rain={w.Rain:F2} snow={w.Snow:F2} fog={w.Fog:F2} dust={w.Dust:F2} quality={q} gradientHits={_gradientHits} gradientMisses={_gradientMisses} rpOverlayHits={_overlayHits} rpOverlayBuilds={_overlayBuilds} singleTimeTrials={_singleTimeTrials} singleTimeLosses={_singleTimeLosses} rp117Combined={combined} rp117CombinedHits={_clearHits} rp117CombinedBuilds={_clearBuilds} rp117CombinedAttempts={_clearAttempts}"));
            }
        }

        // RP03: native-resolution transparent static layers. Colors and alpha
        // are the original integer values; particles and flashes still draw live.
        // Separate caches preserve the original ordering around weather particles.
        private sealed class OverlayCache : IDisposable
        {
            internal Bitmap Image;
            internal object Key;
            internal int Width, Height;
            internal int StableSamples;
            internal bool Valid;
            internal bool Match(object key, int w, int h) => Width == w && Height == h && Equals(Key, key);
            internal void Set(object key, int w, int h)
            {
                // Keep allocated storage across alpha/color changes, never its old pixels.
                if (Width != w || Height != h) Dispose();
                Key = key; Width = w; Height = h; Valid = false; StableSamples = 1;
            }
            public void Dispose() { Image?.Dispose(); Image = null; Key = null; Valid = false; StableSamples = 0; }
        }
        private readonly OverlayCache _timeOverlay = new OverlayCache();
        private readonly OverlayCache _edgeOverlay = new OverlayCache();
        private readonly OverlayCache _clearOverlay = new OverlayCache();
        private long _clearAttempts, _clearHits, _clearBuilds;
        private const int ClearStableSamples = 16;
        private long _overlayHits, _overlayBuilds;
        private object _timeCandidate;
        private int _timeRepeats, _timeCooldown;
        private double _directTimeMs;
        private long _singleTimeTrials, _singleTimeLosses;

        private bool DrawCached(IGfx g, int w, int h, OverlayCache cache, object key, Action<IGfx> draw, bool edgeOnly = false, int minSamples = 2, bool discardOnChange = false)
        {
            if (!(g is GdiGfx native) || !native.TryGetCpuRasterOffset(out float dx, out float dy) || dx != 0 || dy != 0 ||
                (long)w * h * 4 > 16L * 1024 * 1024)
            {
                if (discardOnChange) cache.Dispose();
                return false;
            }
            var graphics = native.Native;
            if (graphics.CompositingQuality == CompositingQuality.GammaCorrected)
            {
                if (discardOnChange) cache.Dispose();
                return false;
            }
            // RP120: cache admission includes the complete raster placement
            // state. Interrupted clear intervals must warm up again.
            key = (key, graphics.DpiX, graphics.DpiY, graphics.CompositingQuality,
                graphics.PageUnit, graphics.RenderingOrigin, graphics.InterpolationMode);
            if (!cache.Match(key, w, h))
            {
                // The old combined bitmap will not be drawn for the new key;
                // release it before individual fallback layers are recreated.
                if (discardOnChange) cache.Dispose();
                cache.Set(key, w, h);
                return false;
            }
            if (cache.StableSamples < minSamples) ++cache.StableSamples;
            if (cache.StableSamples < minSamples) return false;
            if (!cache.Valid)
            {
                try
                {
                    Bitmap image = cache.Image ??= new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    image.SetResolution(graphics.DpiX, graphics.DpiY);
                    using (var target = GdiGfx.FromImage(image))
                    {
                        target.Clear(Color.Transparent);
                        target.SmoothingMode = g.SmoothingMode;
                        target.PixelOffsetMode = g.PixelOffsetMode;
                        target.CompositingMode = CompositingMode.SourceOver;
                        target.InterpolationMode = graphics.InterpolationMode;
                        target.Native.PageUnit = graphics.PageUnit;
                        target.Native.RenderingOrigin = graphics.RenderingOrigin;
                        target.Native.CompositingQuality = graphics.CompositingQuality;
                        draw(target);
                    }
                    cache.Valid = true; ++_overlayBuilds;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException)
                { cache.Dispose(); return false; }
            }
            else ++_overlayHits;
            if (edgeOnly)
            {
                // The center is completely transparent; preserve the original gradient
                // geometry and include a two-pixel antialiasing guard.
                int top = Math.Min(h, (int)Math.Ceiling(h * .2f) + 2);
                int side = Math.Min(w, (int)Math.Ceiling(w * .14f) + 2);
                var saved = graphics.Save();
                try
                {
                    using var edges = new Region(new Rectangle(0, 0, w, top));
                    edges.Union(new Rectangle(0, h - top, w, top));
                    edges.Union(new Rectangle(0, 0, side, h));
                    edges.Union(new Rectangle(w - side, 0, side, h));
                    graphics.SetClip(edges, CombineMode.Intersect);
                    graphics.DrawImageUnscaled(cache.Image, 0, 0);
                }
                finally { graphics.Restore(saved); }
            }
            else graphics.DrawImageUnscaled(cache.Image, 0, 0);
            return true;
        }

        private static (int NightTop, int NightBottom, int Moon, int DawnTop, int DawnBottom,
            int MorningTop, int MorningBottom, int EveningTop, int EveningBottom)
            TimeColors(WeatherState state, bool spring)
        {
            float clear = 1f - .65f * Math.Max(state.Rain, Math.Max(state.Fog, state.Storm));
            float evening = spring ? state.Evening : state.Dusk;
            return (NightTop: state.Night > .01f ? A(88 * state.Night) : 0,
                NightBottom: state.Night > .01f ? A(56 * state.Night) : 0,
                Moon: state.Night > .01f ? A(4 * state.Night) : 0,
                DawnTop: spring && state.Dawn > .01f ? A(30 * state.Dawn * clear) : 0,
                DawnBottom: spring && state.Dawn > .01f ? A(24 * state.Dawn * clear) : 0,
                MorningTop: spring && state.Morning > .01f ? A(10 * state.Morning * clear) : 0,
                MorningBottom: spring && state.Morning > .01f ? A(16 * state.Morning * clear) : 0,
                EveningTop: evening > .01f ? A(24 * evening) : 0,
                EveningBottom: evening > .01f ? A(36 * evening) : 0);
        }

        private static bool HasTimeColors((int NightTop, int NightBottom, int Moon, int DawnTop, int DawnBottom,
            int MorningTop, int MorningBottom, int EveningTop, int EveningBottom) c)
            => (c.NightTop | c.NightBottom | c.Moon | c.DawnTop | c.DawnBottom | c.MorningTop | c.MorningBottom | c.EveningTop | c.EveningBottom) != 0;

        private bool TryDrawClearOverlay(IGfx g, int w, int h, WeatherState state, bool spring, Color tint, float alpha)
        {
            var colors = TimeColors(state, spring);
            if (!HasTimeColors(colors) || A(alpha) == 0)
            {
                _clearOverlay.Dispose();
                return false;
            }
            var key = (colors, tint.ToArgb(), A(alpha), g.SmoothingMode, g.PixelOffsetMode);
            ++_clearAttempts;
            long builds = _overlayBuilds;
            if (!DrawCached(g, w, h, _clearOverlay, key, target =>
            {
                DrawTimeOfDay(target, w, h, state, spring);
                DrawVignette(target, w, h, tint, alpha);
            }, minSamples: ClearStableSamples, discardOnChange: true)) return false;
            if (builds == _overlayBuilds) ++_clearHits;
            else
            {
                ++_clearBuilds;
                // Only the combined surface is needed in this steady state.
                _timeOverlay.Dispose();
                _edgeOverlay.Dispose();
            }
            return true;
        }

        private void DrawCachedTime(IGfx g, int w, int h, WeatherState state, bool spring)
        {
            var colors = TimeColors(state, spring);
            var key = (colors, g.SmoothingMode, g.PixelOffsetMode);
            if (!HasTimeColors(colors)) return;
            // RP98: one gradient is already a single native draw. Avoid a full-screen
            // bitmap build and alpha composite for this common daytime case.
            float evening = spring ? state.Evening : state.Dusk;
            int layers = (state.Night > .01f ? 2 : 0) +
                (spring && state.Dawn > .01f ? 1 : 0) +
                (spring && state.Morning > .01f ? 1 : 0) + (evening > .01f ? 1 : 0);
            if (layers == 1)
            {
                // A stable alpha/color tuple can use the existing full-resolution overlay.
                // Build only after repeated samples; compare a warm blit against direct paint.
                object candidate = (key, w, h);
                if (!Equals(_timeCandidate, candidate))
                { _timeCandidate = candidate; _timeRepeats = 0; _directTimeMs = 0; }
                ++_timeRepeats;
                if (_timeCooldown > 0) --_timeCooldown;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                long builds = _overlayBuilds;
                if (_timeRepeats >= 3 && _timeCooldown == 0 &&
                    DrawCached(g, w, h, _timeOverlay, key, target => DrawTimeOfDay(target, w, h, state, spring)))
                {
                    if (_overlayBuilds == builds)
                    {
                        ++_singleTimeTrials;
                        double cost = ProfileMs(System.Diagnostics.Stopwatch.GetTimestamp() - start);
                        if (_directTimeMs > 0 && cost > _directTimeMs * 1.15)
                        { ++_singleTimeLosses; _timeCooldown = 120; }
                    }
                    return;
                }
                // Exclude failed cache/build preflight time from direct measurement.
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                DrawTimeOfDay(g, w, h, state, spring);
                double directMs = ProfileMs(System.Diagnostics.Stopwatch.GetTimestamp() - start);
                _directTimeMs = _directTimeMs <= 0 ? directMs : _directTimeMs * .8 + directMs * .2;
                return;
            }
            if (!DrawCached(g, w, h, _timeOverlay, key, target => DrawTimeOfDay(target, w, h, state, spring)))
                DrawTimeOfDay(g, w, h, state, spring);
        }

        private void DrawCachedEdge(IGfx g, int w, int h, Color tint, float alpha)
        {
            var key = (tint.ToArgb(), A(alpha), g.SmoothingMode, g.PixelOffsetMode);
            if (!DrawCached(g, w, h, _edgeOverlay, key, target => DrawVignette(target, w, h, tint, alpha), edgeOnly: true))
                DrawVignette(g, w, h, tint, alpha);
        }

        // Weather disabled, empty weather, or renderer disposal: do not keep
        // native-resolution surfaces or stale admission/cost state.
        internal void ReleaseOverlayCaches()
        {
            _timeOverlay.Dispose(); _edgeOverlay.Dispose(); _clearOverlay.Dispose();
            _timeCandidate = null;
            _timeRepeats = _timeCooldown = 0;
            _directTimeMs = 0;
        }

        public void Dispose()
        {
            ReleaseOverlayCaches();
            foreach (var entry in _gradients) entry?.Brush.Dispose();
            Array.Clear(_gradients, 0, _gradients.Length);
        }

        // ------------------------------------------------------------------ 도우미

        private void VGrad(IGfx g, float x, float y, float w, float h, Color top, Color bottom)
        {
            if (w <= 0f || h <= 0f || (top.A == 0 && bottom.A == 0)) return;
            g.FillRectangle(Gradient(new RectangleF(x, y - 1f, w, h + 2f), top, bottom, false), x, y, w, h);
        }

        private void HGrad(IGfx g, float x, float y, float w, float h, Color left, Color right)
        {
            if (w <= 0f || h <= 0f || (left.A == 0 && right.A == 0)) return;
            g.FillRectangle(Gradient(new RectangleF(x - 1f, y, w + 2f, h), left, right, true), x, y, w, h);
        }

        /// <summary>네 가장자리에서 안쪽으로 옅어지는 어둠.</summary>
        private void DrawVignette(IGfx g, int W, int H, Color c, float alpha)
        {
            Color c0 = Color.FromArgb(A(alpha), c), c1 = Color.FromArgb(0, c);
            float t = H * 0.2f, s = W * 0.14f;
            VGrad(g, 0, 0, W, t, c0, c1); VGrad(g, 0, H - t, W, t, c1, c0);
            HGrad(g, 0, 0, s, H, c0, c1); HGrad(g, W - s, 0, s, H, c1, c0);
        }

        /// <summary>부드러운 덩어리: 겹친 세 타원으로 가장자리를 풀어 준다.</summary>
        private void Puff(IGfx g, Color c, float cx, float cy, float rx, float ry, float alpha)
        {
            if (A(alpha * 0.94f) == 0) return;
            for (int k = 0; k < 3; ++k)
            {
                float s = 1f - k * 0.28f;
                int a = A(alpha * (0.34f + 0.3f * k));
                if (a == 0) continue;
                g.FillEllipse(_res.Brush(Color.FromArgb(a, c)), cx - rx * s, cy - ry * s, rx * s * 2f, ry * s * 2f);
            }
        }

        // ------------------------------------------------------------------ 낮밤

        private void DrawTimeOfDay(IGfx g, int W, int H, WeatherState w, bool spring)
        {
            if (w.Night > 0.01f)
            {
                VGrad(g, 0, 0, W, H, Color.FromArgb(A(88 * w.Night), 12, 22, 48), Color.FromArgb(A(56 * w.Night), 24, 38, 62));       // 하늘 쪽이 더 깊은 남색
                g.FillRectangle(_res.Brush(A(4 * w.Night), 100, 135, 210), 0, 0, W, H);                                              // 달빛 같은 푸른 기운
            }
            if (spring)
            {
                float clear = 1f - .65f * Math.Max(w.Rain, Math.Max(w.Fog, w.Storm));
                if (w.Dawn > .01f)
                    VGrad(g, 0, 0, W, H, Color.FromArgb(A(30*w.Dawn*clear), 105, 140, 195), Color.FromArgb(A(24*w.Dawn*clear), 245, 192, 175));
                if (w.Morning > .01f)
                    VGrad(g, 0, 0, W, H, Color.FromArgb(A(10*w.Morning*clear), 235, 245, 220), Color.FromArgb(A(16*w.Morning*clear), 255, 226, 170));
            }
            float evening = spring ? w.Evening : w.Dusk;
            if (evening > 0.01f)
            {
                VGrad(g, 0, 0, W, H, Color.FromArgb(A(24 * evening), 125, 90, 125), Color.FromArgb(A(36 * evening), 255, 180, 110));     // 위는 보랏빛, 아래(지평선 쪽)는 주황
            }
        }

        // ------------------------------------------------------------------ 안개

        private static Color FogColor(MapKind k)
        {
            switch (k)
            {
                case MapKind.Desert: return Color.FromArgb(214, 176, 110);
                case MapKind.Snow: return Color.FromArgb(226, 236, 248);
                case MapKind.Swamp: return Color.FromArgb(150, 176, 140);
                case MapKind.Ruins: return Color.FromArgb(176, 176, 186);
                default: return Color.FromArgb(206, 216, 222);
            }
        }

        private void DrawFog(IGfx g, int W, int H, long now, MapKind kind, float fog)
        {
            Color c = FogColor(kind);
            VGrad(g, 0, 0, W, H, Color.FromArgb(A(18 * fog), c), Color.FromArgb(A(52 * fog), c));            // 아래로 갈수록 짙다
            // 천천히 흘러가는 안개 덩어리: 위층은 느리고 옅고 높으며, 아래층은 빠르고 짙고 낮다
            for (int i = 0; i < 8; ++i)
            {
                float depth = i / 7f;
                float ph = (now / (64000f - depth * 30000f) + i * 0.37f) % 1f;
                float cx = -W * 0.35f + ph * W * 1.7f;
                float cy = H * (0.34f + 0.52f * depth) + Sin(now / 4300.0 + i * 1.9) * H * 0.025f;
                float rx = W * (0.30f + 0.06f * (i % 3)) * (0.9f + 0.3f * depth), ry = H * (0.10f + 0.07f * depth);
                float a = 48f * fog * (0.45f + 0.55f * depth) * (0.75f + 0.25f * Sin(now / 3100.0 + i));
                if (cx + rx <= 0 || cx - rx >= W || cy + ry <= 0 || cy - ry >= H) continue;
                Puff(g, c, cx, cy, rx, ry, a);
            }
        }

        // ------------------------------------------------------------------ 모래바람

        private void DrawDust(IGfx g, int W, int H, long now, GfxQuality q, float dust)
        {
            VGrad(g, 0, 0, W, H, Color.FromArgb(A(26 * dust), 190, 140, 80), Color.FromArgb(A(96 * dust), 214, 168, 98));
            // 휘몰아치는 모래 덩어리
            for (int i = 0; i < 6; ++i)
            {
                float sp = 24000f - i * 2200f, ph = (now / sp + i * 0.31f) % 1f;
                float cx = -W * 0.3f + ph * W * 1.6f, cy = H * (0.25f + 0.13f * i) + Sin(now / 1900.0 + i * 1.3) * H * 0.03f;
                float rx = W * (0.34f + 0.05f * (i % 2));
                if (cx + rx <= 0 || cx - rx >= W) continue;
                Puff(g, Color.FromArgb(206, 160, 90), cx, cy, rx, H * 0.1f, 70f * dust);
            }
            // 바람에 날리는 가는 모래 줄기와 알갱이
            int n = (int)(Budget(q, 24, 56, 110) * (0.4f + 0.6f * dust) * (1f + dust));
            for (int i = 0; i < n; ++i)
            {
                float sp = 650f + 750f * Hash(i, 1) + 500f * dust;
                float x = (now * sp / 1000f + Hash(i, 2) * (W + 400f)) % (W + 400f) - 200f;
                float y = Hash(i, 3) * H + Sin(now / 700.0 + i) * 6f;
                float len = 50f + 130f * Hash(i, 4);
                int al = A((30f + 70f * Hash(i, 5)) * dust);
                float wd = 1f + 1.3f * Hash(i, 6);
                if (al > 0 && x + wd >= 0 && x - len - wd <= W && y + wd >= 0 && y - len * 0.06f - wd <= H)
                    g.DrawLine(_res.Pen(al, 236, 200, 130, wd), x, y, x - len, y - len * 0.06f);
                if ((i & 3) == 0 && x + 2.2f >= 0 && x <= W && y + 2.2f >= 0 && y <= H) g.FillEllipse(_res.Brush(A(150 * dust), 232, 196, 124), x, y, 2.2f, 2.2f);
            }
        }

        // ------------------------------------------------------------------ 비

        /// <summary>비구름: 하늘 쪽이 어둡고 전체가 푸르게 가라앉는다. 바닥에는 물안개가 낀다.</summary>
        private void DrawOvercast(IGfx g, int W, int H, float rain, float storm)
        {
            g.FillRectangle(_res.Brush(A(30 * rain + 24 * storm), 24, 34, 54), 0, 0, W, H);
            VGrad(g, 0, 0, W, H * 0.6f, Color.FromArgb(A(120 * rain + 50 * storm), 16, 22, 36), Color.FromArgb(0, 16, 22, 36));
            VGrad(g, 0, H * 0.78f, W, H * 0.22f, Color.FromArgb(0, 150, 170, 190), Color.FromArgb(A(50 * rain), 150, 170, 190));
        }

        private void DrawRain(IGfx g, int W, int H, long now, GfxQuality q, float rain, float storm)
        {
            int n = (int)(Budget(q, 48, 120, 200) * (0.35f + 0.65f * rain) * (1f + 0.5f * storm));
            float gust = 1f + 0.28f * Sin(now / 2300.0) + 0.14f * Sin(now / 870.0 + 1.0);               // 바람이 세졌다 약해졌다
            float slant = (0.20f + 0.14f * storm) * gust;
            float baseLen = 18f + 12f * rain + 10f * storm;
            for (int i = 0; i < n; ++i)
            {
                int m = i % 10, layer = m < 5 ? 0 : (m < 9 ? 1 : 2);                                      // 먼 것 5 : 중간 4 : 가까운 것 1
                float sp = (900f + (i % 5) * 140f + 400f * storm) * (layer == 0 ? 0.7f : (layer == 1 ? 1f : 1.4f));
                float len = baseLen * (layer == 0 ? 0.55f : (layer == 1 ? 1f : 1.7f));
                float wd = layer == 0 ? 1f : (layer == 1 ? 1.5f : 2.4f);
                float al = (layer == 0 ? 0.42f : (layer == 1 ? 0.75f : 1f)) * (0.55f + 0.45f * rain);
                float ph = ((now * sp / 1000f / (H + 60f)) + Hash(i, 11)) % 1f;
                float y = ph * (H + 60f) - 30f;
                float x = Hash(i, 12) * (W + 160f) - 80f - slant * y * 0.4f;
                float hx = x - slant * len, hy = y + len;                                                  // 머리(아래 끝)
                if (Math.Max(x, hx) < 0 || Math.Min(x, hx) > W || y > H || hy < 0) continue;
                g.DrawLine(_res.Pen(A(120f * al), 190, 208, 232, wd), x, y, hx, hy);                        // 꼬리는 옅게
                if (q != GfxQuality.Low || layer != 0) g.DrawLine(_res.Pen(A(235f * al), 226, 238, 252, wd), x + (hx - x) * 0.55f, y + (hy - y) * 0.55f, hx, hy);   // 머리는 밝게
            }
            // 바닥에 닿아 퍼지는 물결과 튀어 오르는 물방울
            int sp2 = n / 4;
            for (int i = 0; i < sp2; ++i)
            {
                float ph = ((now / 520f) + Hash(i, 21) * 3f) % 1f;
                if (ph > 0.62f) continue;
                float u = ph / 0.62f;
                int cyc = (int)(now / 520) % 7;
                float x = Noise.Hash01(i + cyc * 31, 2, 14) * W, y = H * (0.5f + 0.5f * Noise.Hash01(i, 7, 15));
                float r = 2f + 8f * u, depth = (y / H - 0.5f) * 2f;                                         // 아래쪽(가까운 곳)일수록 크다
                r *= 0.7f + 0.6f * depth;
                g.DrawEllipse(_res.Pen(A(130f * (1f - u)), 214, 228, 248, 1.1f), x - r, y - r * 0.32f, r * 2, r * 0.64f);
                if (u < 0.45f && depth > 0.2f)
                    for (int d = 0; d < 3; ++d)
                    {
                        float dir = (d - 1) * 0.9f, up = 11f * u * (1f - u) * 4f;
                        g.FillEllipse(_res.Brush(A(200f * (1f - u * 1.6f)), 226, 238, 252), x + dir * 9f * u - 1f, y - up - 1f, 2f, 2f);
                    }
            }
        }

        // ------------------------------------------------------------------ 번개

        private void DrawLightning(IGfx g, int W, int H, long now, uint zone, float lt)
        {
            g.FillRectangle(_res.Brush(A(46f * lt), 235, 240, 255), 0, 0, W, H);
            VGrad(g, 0, 0, W, H * 0.75f, Color.FromArgb(A(190f * lt), 226, 232, 255), Color.FromArgb(0, 226, 232, 255));        // 하늘이 번쩍인다
            if (lt < 0.3f) return;
            // 갈라지는 번개 줄기: 번쩍이는 한 번(6초 구간)마다 같은 모양
            int win = (int)(now / 6000);
            float bx = W * (0.15f + 0.7f * Noise.Hash01(win, (int)zone, 21u)), by = 0f, bottom = H * (0.42f + 0.2f * Noise.Hash01(win, (int)zone, 22u));
            int segs = 10; float sy = bottom / segs;
            PointF[] pts = _lightningPoints; pts[0] = new PointF(bx, by);
            float x = bx;
            for (int i = 1; i <= segs; ++i)
            {
                x += (Noise.Hash01(win * 17 + i, (int)zone, 23u) - 0.5f) * 90f;
                pts[i] = new PointF(x, i * sy);
            }
            float a = Saturate(lt * 1.3f);
            g.DrawLines(_res.Pen(A(60f * a), 190, 205, 255, 12f), pts);
            g.DrawLines(_res.Pen(A(150f * a), 214, 224, 255, 5f), pts);
            g.DrawLines(_res.Pen(A(255f * a), 255, 255, 255, 1.8f), pts);
            int bi = 4 + (win % 3);                                                                        // 가지: 줄기 중간에서 비스듬히 갈라진다
            float dir = Noise.Hash01(win, (int)zone, 24u) < 0.5f ? -1f : 1f;
            PointF[] br = _lightningBranch; br[0] = pts[bi];
            for (int i = 1; i < 5; ++i) br[i] = new PointF(br[i - 1].X + dir * (22f + 20f * Noise.Hash01(win + i, bi, 25u)), br[i - 1].Y + sy * 0.8f);
            g.DrawLines(_res.Pen(A(120f * a), 214, 224, 255, 3.5f), br);
            g.DrawLines(_res.Pen(A(240f * a), 255, 255, 255, 1.2f), br);
        }

        // ------------------------------------------------------------------ 눈

        private void DrawSnow(IGfx g, int W, int H, long now, GfxQuality q, float snow)
        {
            float blizzard = LevelUpTimeline.SmoothStep(0.72f, 1f, snow);
            float gust = 1f + 0.3f * Sin(now / 2700.0) + 0.12f * Sin(now / 1100.0 + 2.0);
            float wind = (0.12f + 0.95f * blizzard) * gust;
            g.FillRectangle(_res.Brush(A(30 * snow + 40 * blizzard), 226, 236, 250), 0, 0, W, H);
            VGrad(g, 0, H * 0.7f, W, H * 0.3f, Color.FromArgb(0, 240, 246, 255), Color.FromArgb(A(72 * snow), 240, 246, 255));
            if (blizzard > 0.2f)                                                                           // 눈보라: 옆으로 휩쓰는 하얀 안개
                for (int i = 0; i < 4; ++i)
                {
                    float ph = (now / (9000f - i * 1200f) + i * 0.27f) % 1f;
                    Puff(g, Color.FromArgb(236, 242, 252), -W * 0.3f + ph * W * 1.6f, H * (0.3f + 0.17f * i), W * 0.36f, H * 0.08f, 90f * blizzard);
                }
            int n = (int)(Budget(q, 46, 100, 180) * (0.4f + 0.6f * snow) * (1f + 0.6f * blizzard));
            for (int i = 0; i < n; ++i)
            {
                int m = i % 8, layer = m < 4 ? 0 : (m < 7 ? 1 : 2);                                       // 먼 것 4 : 중간 3 : 가까운 것 1
                float size = layer == 0 ? 1.5f + Hash(i, 31) : (layer == 1 ? 2.4f + 1.4f * Hash(i, 31) : 4.2f + 2.6f * Hash(i, 31));
                float fall = (layer == 0 ? 36f : (layer == 1 ? 74f : 130f)) * (0.8f + 0.4f * Hash(i, 32)) * (1f + 0.9f * blizzard);
                float ph = ((now * fall / 1000f / (H + 40f)) + Hash(i, 33)) % 1f;
                float y = ph * (H + 40f) - 20f;
                float amp = layer == 0 ? 10f : (layer == 1 ? 20f : 34f);
                float sway = Sin(now / 1000.0 * (0.7 + 0.9 * Hash(i, 34)) + Hash(i, 35) * 6.283) * amp;
                float x = Hash(i, 36) * (W + 240f) - 120f + sway + wind * y * 0.5f;
                int al = A((layer == 0 ? 140f : (layer == 1 ? 200f : 235f)) * (0.55f + 0.45f * snow));
                float extent = size * 2f;
                float tailX = blizzard > 0.35f && layer > 0 ? x - wind * size * 14f : x;
                if (Math.Max(x, tailX) + extent < 0 || Math.Min(x, tailX) - extent > W ||
                    y + extent < 0 || y - extent - size * 2f > H) continue;
                if (blizzard > 0.35f && layer > 0)                                                         // 눈보라는 가로로 긁히듯 날린다
                    g.DrawLine(_res.Pen(A(al * 0.6f), 240, 246, 255, size * 0.8f), x, y, x - wind * size * 14f, y - size * 2f);
                if (layer == 2) g.FillEllipse(_res.Brush(A(al * 0.22f), 240, 246, 255), x - size * 1.7f, y - size * 1.7f, size * 3.4f, size * 3.4f);   // 가까운 눈송이는 흐릿하게 번진다
                g.FillEllipse(_res.Brush(al, 248, 251, 255), x - size / 2f, y - size / 2f, size, size);
            }
        }
    }
}
