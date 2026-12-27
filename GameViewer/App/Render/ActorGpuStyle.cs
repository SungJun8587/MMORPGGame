using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace GameViewer.App.Render
{
    internal readonly record struct ActorGpuStyle(float R, float G, float B, bool Rounded, bool Bilinear)
    {
        internal static ActorGpuStyle Capture(bool springHero, InterpolationMode mode)
        {
            bool bilinear = mode == InterpolationMode.Bilinear || mode == InterpolationMode.Default;
            if (springHero) return new(1.08f, 1.06f, 1.03f, true, bilinear);
            if (ShadowStyle.ActorTint == null) return new(1f, 1f, 1f, false, bilinear);
            float t = (float)Math.Round(Math.Clamp(ShadowStyle.Dark, 0f, 1f) * 4f) / 4f;
            return new(.94f - .05f*t, .97f - .04f*t, .90f + .05f*t, true, bilinear);
        }

        internal RectangleF Destination(RectangleF r) => Rounded ? Rectangle.Round(r) : r;
        internal bool Matches(RectangleF r, int cell)
        {
            if (cell < 64 || cell > 1024 || !float.IsFinite(r.X) || !float.IsFinite(r.Y) ||
                !float.IsFinite(r.Right) || !float.IsFinite(r.Bottom) || r.Width <= 0 || r.Height <= 0) return false;
            if (GameViewer.Core.Logic.RenderWorkPolicy.DirectActorPixelMatch(r.X,r.Y,r.Width,r.Height,cell)) return true;
            // HQ/GDI custom reconstruction is intentionally not replaced by bilinear.
            return Bilinear && r.Width >= cell*.60f && r.Height >= cell*.60f &&
                r.Width <= cell*1.05f && r.Height <= cell*1.05f;
        }
    }
}
