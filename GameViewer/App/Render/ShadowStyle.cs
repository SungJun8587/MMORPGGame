//***************************************************************************
// ShadowStyle.cs : 그림자 색과 짙기를 존 분위기에 맞춘다. 캐릭터, 나무, 소품이 같은 색과 같은 방향(빛은 왼쪽 위, 그림자는 오른쪽 아래)을 쓴다.
//***************************************************************************
using System;
using System.Drawing;
using GameViewer.Core.Logic;

namespace GameViewer.App.Render
{
    public static class ShadowStyle
    {
        /// <summary>지금 프레임의 시간대/날씨가 그림자에 주는 영향. SceneRenderer 가 장면을 그리기 전에 정한다.</summary>
        public static ShadowLight Light = LightRules.Day;
        /// <summary>지금 얼마나 어두운가 0..1 (밤/동굴). 스킬 빛 같은 광원 효과의 세기에 쓴다.</summary>
        public static float Dark;
        public static float CastX { get; private set; } = 1f;
        public static float CastY { get; private set; } = .32f;
        public static void UpdateSun(long now, bool enabled)
        {
            double phase = ((now % WeatherRules.DayMs + WeatherRules.StartOffsetMs) % WeatherRules.DayMs) / (double)WeatherRules.DayMs;
            double angle = phase * Math.PI * 2.0;
            CastX = enabled ? (float)Math.Cos(angle - .65) : 1f;
            CastY = enabled ? .32f + .16f * (float)Math.Sin(angle) : .32f;
        }

        /// <summary>존 색에 시간대/날씨를 얹은 그림자 색과 짙기, 그리고 길이 곱.</summary>
        public static void Lit(out int r, out int g, out int b, out float mul, out float lenMul)
        {
            Tone(ZoneTheme.Current, out r, out g, out b, out mul);
            ShadowLight l = Light;
            if (l.TintAmt > 0f)
            {
                r = (int)(r + (l.TintR - r) * l.TintAmt); g = (int)(g + (l.TintG - g) * l.TintAmt); b = (int)(b + (l.TintB - b) * l.TintAmt);
            }
            mul *= l.Strength; lenMul = l.Length;
        }

        /// <summary>존 분위기에 맞는 그림자 색과 짙기. 눈/하늘은 푸르고 옅게, 사막/해안은 따뜻한 갈색, 화산/어둠/수정은 짙고 검게, 숲/늪은 초록 검정.</summary>
        public static void Tone(MapKind k, out int r, out int g, out int b, out float mul)
        {
            switch (k)
            {
                case MapKind.Snow: r = 30; g = 46; b = 92; mul = 0.75f; break;
                case MapKind.Sky: r = 70; g = 84; b = 140; mul = 0.60f; break;
                case MapKind.Desert: r = 70; g = 36; b = 12; mul = 0.85f; break;
                case MapKind.Coast: r = 40; g = 44; b = 24; mul = 0.80f; break;
                case MapKind.Volcano: r = 20; g = 4; b = 2; mul = 1.15f; break;
                case MapKind.Dark: r = 6; g = 0; b = 14; mul = 1.25f; break;
                case MapKind.Crystal: r = 8; g = 4; b = 30; mul = 1.20f; break;
                case MapKind.Swamp: r = 2; g = 14; b = 8; mul = 1.10f; break;
                case MapKind.Ruins: r = 14; g = 12; b = 18; mul = 1.0f; break;
                default: r = 4; g = 16; b = 8; mul = 1.0f; break;
            }
        }

        // Subtle forest color grade for world actors only; cached, no per-frame allocation.
        // Five bounded, reusable grades. WeatherLayer already darkens the scene;
        // only a subtle chromatic correction is applied here, not a second night overlay.
        private static readonly System.Drawing.Imaging.ImageAttributes[] ForestActorTints = CreateActorTints();
        private static System.Drawing.Imaging.ImageAttributes[] CreateActorTints()
        {
            var grades = new System.Drawing.Imaging.ImageAttributes[5];
            for (int i = 0; i < grades.Length; i++)
            {
                float t = i / 4f;
                var a = new System.Drawing.Imaging.ImageAttributes();
                GfxAttr.SetColorMatrix(a, new System.Drawing.Imaging.ColorMatrix(new float[][] {
                    new float[] { .94f - .05f * t, 0, 0, 0, 0 }, new float[] { 0, .97f - .04f * t, 0, 0, 0 },
                    new float[] { 0, 0, .90f + .05f * t, 0, 0 }, new float[] { 0, 0, 0, 1, 0 },
                    new float[] { 0, 0, 0, 0, 1 } }));
                grades[i] = a;
            }
            return grades;
        }
        public static System.Drawing.Imaging.ImageAttributes ActorTint =>
            ZoneTheme.Current == MapKind.Forest ? ForestActorTints[(int)Math.Round(Math.Clamp(Dark, 0f, 1f) * 4f)] : null;

        // HQ contact shadows: all zones: reuse the existing HQ shadow setting and cached brushes.
        public static bool HqContactEnabled(ViewState v, float radius)
        {
            return GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableHqShadows &&
                v.Settings.Quality != GfxQuality.Low && radius >= 4f;
        }

        // Screen-space contact/AO approximation, not geometry-based ambient occlusion.
        // At most four ellipses; alpha is applied once using the shared zone lighting.
        public static void HqContact(IGfx g, Resources res, float x, float y, float rx, float ry,
            float alpha, bool high)
        {
            if (rx < 0.5f || ry < 0.5f || alpha <= 0f) return;
            Lit(out int r, out int gg, out int b, out float mul, out _);
            alpha *= Math.Clamp(mul, 0f, 1.25f);
            if (high) Ellipse(g, res, x, y, rx * 1.30f, ry * 1.24f, alpha * 0.10f, r, gg, b);
            Ellipse(g, res, x, y, rx, ry, alpha * 0.20f, r, gg, b);
            Ellipse(g, res, x, y, rx * 0.70f, ry * 0.70f, alpha * 0.38f, r, gg, b);
            if (high) Ellipse(g, res, x, y, rx * 0.40f, ry * 0.42f, alpha * 0.48f, r, gg, b);
        }

        // Actor contact: lift weakens the core faster than the soft outer penumbra.
        public static void ActorContact(IGfx g, Resources res, float x, float y,
            float rx, float ry, float lift, float alpha, bool high)
        {
            if (rx < .5f || ry < .5f || alpha <= 0f) return;
            Lit(out int r, out int gg, out int b, out float mul, out _);
            float grounded = 1f / (1f + Math.Max(0f, lift) * 2f);
            // Contact occlusion persists even when directional sunlight is weak.
            Tone(ZoneTheme.Current, out _, out _, out _, out float zoneStrength);
            alpha *= Math.Clamp(Math.Max(mul, zoneStrength * .65f), 0f, 1.25f);
            Ellipse(g, res, x, y, rx * 1.28f, ry * 1.22f, alpha * .12f, r, gg, b);
            Ellipse(g, res, x, y, rx * .94f, ry * .88f, alpha * .24f, r, gg, b);
            Ellipse(g, res, x, y, rx * .66f, ry * .65f, alpha * .52f * grounded, r, gg, b);
            if (high) Ellipse(g, res, x, y, rx * .38f, ry * .40f, alpha * .48f * grounded, r, gg, b);
        }

        // Broad, low-opacity local ambient shading, independent of cast length.
        public static void AmbientPatch(IGfx g, Resources res, float x, float y,
            float rx, float ry, float alpha, bool high)
        {
            if (rx < 2f || ry < 2f || alpha <= 0f) return;
            Tone(ZoneTheme.Current, out int r, out int gg, out int b, out float mul);
            alpha *= Math.Clamp(mul, 0f, 1.25f);
            Ellipse(g, res, x, y, rx, ry, alpha * .40f, r, gg, b);
            if (high) Ellipse(g, res, x, y, rx * .72f, ry * .72f, alpha * .60f, r, gg, b);
        }

        // Soft contact approximation using cached solid brushes; no per-object bitmap.
        public static void Contact(IGfx g, Resources res, float x, float y, float rx, float ry, float alpha, bool detail)
        {
            if (rx < 0.5f || ry < 0.5f || alpha <= 0f) return;
            Lit(out int r, out int gg, out int b, out float mul, out _);
            alpha *= mul;
            if (detail)
                Ellipse(g, res, x, y, rx * 1.22f, ry * 1.08f, alpha * 0.08f, r, gg, b);
            if (detail)
                Ellipse(g, res, x, y, rx, ry * 0.84f, alpha * 0.14f, r, gg, b);
            Ellipse(g, res, x, y, rx * 0.76f, ry * 0.65f, alpha * 0.36f, r, gg, b);
            if (detail)
                Ellipse(g, res, x, y, rx * 0.42f, ry * 0.36f, alpha * 0.62f, r, gg, b);
        }

        public static void Canopy(IGfx g, Resources res, float x, float y, float rx, float ry, float cast, float alpha, bool detail)
        {
            Lit(out int r, out int gg, out int b, out float mul, out float len);
            cast *= len;
            Ellipse(g, res, x + cast * 0.76f * CastX, y + cast * 0.76f * CastY, rx + cast * 0.30f, ry * 0.92f, alpha * mul * 0.25f, r, gg, b);
            if (detail)
            {
                Ellipse(g, res, x + cast * 0.48f * CastX, y + cast * 0.48f * CastY, rx * 0.80f + cast * 0.18f, ry * 0.74f, alpha * mul * 0.23f, r, gg, b);
                Ellipse(g, res, x + cast * 0.98f * CastX, y + cast * 0.98f * CastY, rx * 0.57f, ry * 0.58f, alpha * mul * 0.19f, r, gg, b);
            }
        }

        private static void Ellipse(IGfx g, Resources res, float x, float y, float rx, float ry, float a, int r, int gg, int b)
        {
            // Quantize alpha to reduce distinct brush cache entries.
            int opacity = Math.Min(255, Math.Max(0, (int)Math.Round(a / 4f) * 4));
            if (opacity == 0 || rx < 0.5f || ry < 0.5f) return;
            g.FillEllipse(res.Brush(opacity, r, gg, b), x - rx, y - ry, rx * 2f, ry * 2f);
        }

        /// <summary>건물(가판/집)의 밑면 그림자: 그림 밑변을 따라 가로로 넓고 낮은 타원 세 겹. 건물이 바닥에 붙어 보이게 한다. halfW/halfH 는 가장 바깥 타원의 반폭/반높이(화면 픽셀).</summary>
        public static void Base(IGfx g, Resources res, float x, float y, float halfW, float halfH, float a)
        {
            int r, gg, b; float mul, lm; Lit(out r, out gg, out b, out mul, out lm);
            a *= mul;
            g.FillEllipse(res.Brush((int)Math.Min(255f, a * 0.55f), r, gg, b), x - halfW, y - halfH, halfW * 2f, halfH * 2f);
            g.FillEllipse(res.Brush((int)Math.Min(255f, a * 0.8f), r, gg, b), x - halfW * 0.88f, y - halfH * 0.78f, halfW * 1.76f, halfH * 1.56f);
            g.FillEllipse(res.Brush((int)Math.Min(255f, a * 1.1f), r, gg, b), x - halfW * 0.72f, y - halfH * 0.52f, halfW * 1.44f, halfH * 1.04f);
        }

        /// <summary>바닥에 놓인 물체의 그림자: 밑동 타원 두 겹 + 오른쪽 아래로 길게 드리우는 두 겹. half 는 밑동 반폭, cast 는 드리우는 길이(둘 다 화면 픽셀), a 는 기본 알파.</summary>
        public static void Object(IGfx g, Resources res, float x, float y, float half, float cast, float a)
        {
            int r, gg, b; float mul, lm; Lit(out r, out gg, out b, out mul, out lm);
            a *= mul; cast *= lm;
            if (cast > 2f)
            {
                g.FillEllipse(res.Brush((int)Math.Min(255f, a * 0.8f), r, gg, b), x - half * 0.9f + cast * 0.15f, y - half * 0.30f + cast * 0.05f, half * 1.8f + cast, half * 0.62f);
                g.FillEllipse(res.Brush((int)Math.Min(255f, a * 1.1f), r, gg, b), x - half * 0.7f + cast * 0.1f, y - half * 0.22f, half * 1.4f + cast * 0.6f, half * 0.46f);
            }
            g.FillEllipse(res.Brush((int)Math.Min(255f, a), r, gg, b), x - half * 1.05f, y - half * 0.28f, half * 2.1f, half * 0.86f);
            g.FillEllipse(res.Brush((int)Math.Min(255f, a * 1.2f), r, gg, b), x - half * 0.6f, y - half * 0.16f, half * 1.2f, half * 0.52f);
        }
    }
}
