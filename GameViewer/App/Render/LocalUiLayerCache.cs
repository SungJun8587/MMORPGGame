using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace GameViewer.App.Render
{
    // RP107/108: bounded retained local UI rectangles, not a retained whole frame.
    // Only unchanged content and exact pixel phase reuse a surface.
    internal sealed class LocalUiLayerCache : IDisposable
    {
        private const int MaxEntries = 96;
        private const long MaxBytes = 2L * 1024 * 1024;
        private readonly record struct Style(float DpiX, float DpiY, SmoothingMode Smooth,
            InterpolationMode Interpolation, PixelOffsetMode Pixel, CompositingQuality Quality,
            TextRenderingHint Text, int Contrast, GraphicsUnit Unit, Point Origin);
        private readonly record struct Key(object Content, Style State, RectangleF Relative, Size Size);
        private readonly Dictionary<Key, Bitmap> _entries = new();
        private readonly Queue<Key> _order = new();
        private readonly HashSet<Key> _observed = new();
        private long _bytes;
        internal long Hits { get; private set; }
        internal long Builds { get; private set; }

        internal bool TryDraw(IGfx g, object content, RectangleF rect, Action<IGfx> draw)
        {
            if (!(g is GdiGfx gd) || !gd.TryGetCpuRasterOffset(out _, out _) ||
                rect.Width <= 0 || rect.Height <= 0 || !float.IsFinite(rect.X) || !float.IsFinite(rect.Y) ||
                !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height) || rect.Width > 1024 || rect.Height > 256 ||
                Math.Abs(rect.X) > 100000 || Math.Abs(rect.Y) > 100000) return false;
            var native = gd.Native;
            var style = new Style(native.DpiX, native.DpiY, g.SmoothingMode, g.InterpolationMode, g.PixelOffsetMode,
                native.CompositingQuality, g.TextRenderingHint, native.TextContrast, native.PageUnit, native.RenderingOrigin);
            if (style.Quality == CompositingQuality.GammaCorrected || style.Text == TextRenderingHint.ClearTypeGridFit) return false;
            var bounds = Rectangle.FromLTRB((int)Math.Floor(rect.Left)-4, (int)Math.Floor(rect.Top)-4,
                (int)Math.Ceiling(rect.Right)+4, (int)Math.Ceiling(rect.Bottom)+4);
            var rel = new RectangleF(rect.X-bounds.X, rect.Y-bounds.Y, rect.Width, rect.Height);
            // No approximate fractional phase or size rounding in the lookup.
            var key = new Key(content, style, rel, bounds.Size);
            if (_entries.TryGetValue(key, out var hit))
            {
                native.DrawImageUnscaled(hit, bounds.X, bounds.Y); ++Hits; return true;
            }
            // Do not allocate bitmaps for one-off strings, coordinates or animation.
            if (_observed.Count >= MaxEntries * 2) _observed.Clear();
            if (_observed.Add(key)) return false;
            long bytes = (long)bounds.Width * bounds.Height * 4;
            if (bytes <= 0 || bytes > MaxBytes) return false;
            while (_entries.Count >= MaxEntries || _bytes + bytes > MaxBytes)
            {
                var oldKey = _order.Dequeue(); var old = _entries[oldKey];
                _bytes -= (long)old.Width * old.Height * 4;
                _entries.Remove(oldKey); old.Dispose();
            }
            Bitmap bitmap = null;
            try
            {
                bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppPArgb);
                bitmap.SetResolution(style.DpiX, style.DpiY);
                using (var target = GdiGfx.FromImage(bitmap))
                {
                    target.Clear(Color.Transparent);
                    target.SmoothingMode = style.Smooth; target.InterpolationMode = style.Interpolation;
                    target.PixelOffsetMode = style.Pixel; target.TextRenderingHint = style.Text;
                    target.Native.TextContrast = style.Contrast; target.Native.PageUnit = style.Unit;
                    target.Native.CompositingQuality = style.Quality;
                    target.Native.RenderingOrigin = new Point(style.Origin.X-bounds.X, style.Origin.Y-bounds.Y);
                    target.TranslateTransform(-bounds.X, -bounds.Y);
                    draw(target);
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException)
            { bitmap?.Dispose(); return false; }
            _entries.Add(key, bitmap); _order.Enqueue(key); _bytes += bytes; ++Builds;
            native.DrawImageUnscaled(bitmap, bounds.X, bounds.Y);
            return true;
        }

        public void Dispose()
        {
            foreach (var bitmap in _entries.Values) bitmap.Dispose();
            _entries.Clear(); _order.Clear(); _observed.Clear(); _bytes = 0;
        }
    }
}
