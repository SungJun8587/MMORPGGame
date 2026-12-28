using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace GameViewer.App.Render
{
    // RP94: retained CPU composition of contiguous static sprite runs only.
    // No actors, weather, animated props, or depth boundaries are cached.
    internal sealed class CpuWorldRunCache : IDisposable
    {
        private const int MaxEntries = 4, MaxPixels = 512 * 1024;
        private readonly List<Entry> _entries = new(MaxEntries);
        private MapScene _map;
        private bool _builtThisFrame;
        internal long Hits { get; private set; }
        internal long Builds { get; private set; }
        internal long Sprites { get; private set; }
        private readonly record struct State(float DpiX, float DpiY, InterpolationMode Interpolation,
            SmoothingMode Smoothing, PixelOffsetMode Pixel, CompositingQuality Quality, Point Origin);
        private sealed class Entry : IDisposable
        {
            internal State Style;
            internal Rectangle Bounds;
            internal WorldGpuSprite[] Items;
            internal int[] Versions;
            internal Bitmap Surface;
            public void Dispose() { Surface?.Dispose(); }
        }

        internal void Begin(MapScene map)
        {
            if (!ReferenceEquals(map, _map)) { Dispose(); _map = map; }
            _builtThisFrame = false;
        }

        internal bool TryDraw(GdiGfx g, List<WorldGpuSprite> sprites, int width, int height)
        {
            if (sprites.Count < 3 || !g.TryGetWorldPrefixOffset(out float dx, out float dy) || dx != 0f || dy != 0f)
                return false;
            RectangleF union = sprites[0].Destination;
            foreach (var sprite in sprites) union = RectangleF.Union(union, sprite.Destination);
            // Keep clipped or excessive sparse runs in the normal painter.
            if (union.Left < 2 || union.Top < 2 || union.Right > width - 2 || union.Bottom > height - 2)
                return false;
            Rectangle bounds = Rectangle.FromLTRB((int)Math.Floor(union.Left)-2, (int)Math.Floor(union.Top)-2,
                (int)Math.Ceiling(union.Right)+2, (int)Math.Ceiling(union.Bottom)+2);
            if ((long)bounds.Width * bounds.Height > MaxPixels || bounds.Width <= 0 || bounds.Height <= 0)
                return false;
            var native = g.Native;
            var style = new State(native.DpiX, native.DpiY, native.InterpolationMode,
                native.SmoothingMode, native.PixelOffsetMode, native.CompositingQuality, native.RenderingOrigin);
            // Gamma-corrected composition is deliberately never regrouped.
            if (style.Quality == CompositingQuality.GammaCorrected) return false;
            Entry found = null;
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Style != style || entry.Bounds != bounds || entry.Items.Length != sprites.Count) continue;
                bool same = true;
                for (int j = 0; j < sprites.Count; j++)
                    if (!ReferenceEquals(entry.Items[j].Image, sprites[j].Image) ||
                        entry.Items[j].Destination != sprites[j].Destination ||
                        entry.Versions[j] != GfxImages.Version(sprites[j].Image)) { same = false; break; }
                if (!same) continue;
                found = entry; _entries.RemoveAt(i); _entries.Add(entry); break;
            }
            if (found == null)
            {
                if (_entries.Count == MaxEntries) { _entries[0].Dispose(); _entries.RemoveAt(0); }
                found = new Entry { Style = style, Bounds = bounds, Items = sprites.ToArray(), Versions = new int[sprites.Count] };
                for (int i = 0; i < sprites.Count; i++) found.Versions[i] = GfxImages.Version(sprites[i].Image);
                _entries.Add(found);
                return false; // admit only a repeated exact run, not a moving camera miss
            }
            if (found.Surface == null)
            {
                if (_builtThisFrame) return false;
                _builtThisFrame = true;
                Bitmap surface = null;
                try
                {
                    surface = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppPArgb);
                    surface.SetResolution(style.DpiX, style.DpiY);
                    using (var target = Graphics.FromImage(surface))
                    {
                        target.Clear(Color.Transparent);
                        target.PageUnit = GraphicsUnit.Pixel;
                        target.InterpolationMode = style.Interpolation;
                        target.SmoothingMode = style.Smoothing;
                        target.PixelOffsetMode = style.Pixel;
                        target.CompositingQuality = style.Quality;
                        target.RenderingOrigin = new Point(style.Origin.X - bounds.X, style.Origin.Y - bounds.Y);
                        target.TranslateTransform(-bounds.X, -bounds.Y);
                        foreach (var item in sprites)
                            target.DrawImage(item.Image, item.Destination,
                                new RectangleF(0, 0, item.Image.Width, item.Image.Height), GraphicsUnit.Pixel);
                    }
                    found.Surface = surface; surface = null; ++Builds;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException)
                { surface?.Dispose(); _entries.Remove(found); return false; }
            }
            else ++Hits;
            native.DrawImageUnscaled(found.Surface, bounds.X, bounds.Y);
            Sprites += sprites.Count;
            return true;
        }
        public void Dispose()
        {
            foreach (var entry in _entries) entry.Dispose();
            _entries.Clear(); _map = null;
        }
    }
}
