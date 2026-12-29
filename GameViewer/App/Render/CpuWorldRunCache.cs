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
        private const int MaxPixels = 512 * 1024;
        private readonly int _maxEntries, _minItems, _maxBuilds;
        private readonly long _maxBytes;
        private readonly List<Entry> _entries = new();
        private readonly List<WorldGpuSprite> _single = new(1);
        private int _builtThisFrame, _admittedThisFrame, _singleChecks;
        private long _frame;
        private long _bytes;
        internal CpuWorldRunCache(int maxEntries = 8, int minItems = 2, long maxBytes = 8L*1024*1024, int maxBuilds = 1)
        { _maxEntries = maxEntries; _minItems = minItems; _maxBytes = maxBytes; _maxBuilds = maxBuilds; }
        internal long Attempts { get; private set; }
        internal long GeometryRejects { get; private set; }
        internal long Cold { get; private set; }
        internal long TranslatedHits { get; private set; }
        internal long Bytes => _bytes;
        internal bool TryDrawSingle(GdiGfx g, Bitmap image, RectangleF dest, int width, int height)
        {
            if (_singleChecks >= 64 || dest.Width * dest.Height < 1024f) return false;
            ++_singleChecks;
            _single.Clear(); _single.Add(new WorldGpuSprite(image, dest));
            try { return TryDraw(g, _single, width, height); }
            finally { _single.Clear(); }
        }
        private MapScene _map;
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
            internal long LastSeen;
            public void Dispose() { Surface?.Dispose(); }
        }

        internal void Begin(MapScene map)
        {
            if (!ReferenceEquals(map, _map)) { Dispose(); _map = map; }
            _builtThisFrame = 0; _admittedThisFrame = 0; _singleChecks = 0; ++_frame;
        }

        internal bool TryDraw(GdiGfx g, List<WorldGpuSprite> sprites, int width, int height)
        {
            if (sprites.Count < _minItems) return false;
            ++Attempts;
            if (!g.TryGetCpuRasterOffset(out float dx, out float dy))
            { ++GeometryRejects; return false; }
            RectangleF union = sprites[0].Destination;
            foreach (var sprite in sprites) union = RectangleF.Union(union, sprite.Destination);
            // Accept partially clipped sprites; reject offscreen and excessive sparse runs.
            if (!float.IsFinite(union.X) || !float.IsFinite(union.Y) || !float.IsFinite(union.Width) ||
                !float.IsFinite(union.Height) || union.Width <= 0 || union.Height <= 0 ||
                union.Left < -4096 || union.Top < -4096 || union.Right > width + 4096 || union.Bottom > height + 4096 ||
                union.Right + dx <= 0 || union.Bottom + dy <= 0 || union.Left + dx >= width || union.Top + dy >= height)
            { ++GeometryRejects; return false; }
            Rectangle bounds = Rectangle.FromLTRB((int)Math.Floor(union.Left)-2, (int)Math.Floor(union.Top)-2,
                (int)Math.Ceiling(union.Right)+2, (int)Math.Ceiling(union.Bottom)+2);
            if ((long)bounds.Width * bounds.Height > MaxPixels || bounds.Width <= 0 || bounds.Height <= 0)
            { ++GeometryRejects; return false; }
            long bytes = (long)bounds.Width * bounds.Height * 4;
            var native = g.Native;
            var style = new State(native.DpiX, native.DpiY, native.InterpolationMode,
                native.SmoothingMode, native.PixelOffsetMode, native.CompositingQuality, native.RenderingOrigin);
            // Gamma-corrected composition is deliberately never regrouped.
            if (style.Quality == CompositingQuality.GammaCorrected) return false;
            Entry found = null;
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Style != style || entry.Bounds.Size != bounds.Size || entry.Items.Length != sprites.Count) continue;
                bool same = true;
                for (int j = 0; j < sprites.Count; j++)
                    if (!ReferenceEquals(entry.Items[j].Image, sprites[j].Image) ||
                        !SamePhase(entry.Items[j].Destination, entry.Bounds, sprites[j].Destination, bounds) ||
                        entry.Versions[j] != GfxImages.Version(sprites[j].Image)) { same = false; break; }
                if (!same) continue;
                found = entry; found.LastSeen = _frame; _entries.RemoveAt(i); _entries.Add(entry); break;
            }
            if (found == null)
            {
                ++Cold;
                if (_admittedThisFrame >= Math.Min(12, _maxEntries)) return false;
                if (_entries.Count >= _maxEntries)
                {
                    int victim = _entries.FindIndex(x => x.Surface == null && x.LastSeen < _frame - 1);
                    if (victim < 0) victim = _entries.FindIndex(x => x.LastSeen < _frame - 1);
                    if (victim < 0) return false;
                    RemoveAt(victim);
                }
                ++_admittedThisFrame;
                found = new Entry { Style = style, Bounds = bounds, Items = sprites.ToArray(), Versions = new int[sprites.Count], LastSeen = _frame };
                for (int i = 0; i < sprites.Count; i++) found.Versions[i] = GfxImages.Version(sprites[i].Image);
                _entries.Add(found);
                return false; // admit only a repeated exact run, not a moving camera miss
            }
            if (found.Surface == null)
            {
                if (_builtThisFrame >= _maxBuilds || bytes > _maxBytes) return false;
                ++_builtThisFrame;
                while (_bytes + bytes > _maxBytes)
                {
                    int victim = _entries.FindIndex(x => x.Surface != null && !ReferenceEquals(x, found));
                    if (victim < 0) return false;
                    RemoveAt(victim);
                }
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
                    found.Surface = surface; found.Bounds = bounds; found.Items = sprites.ToArray(); surface = null; _bytes += bytes; ++Builds;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException || ex is OutOfMemoryException)
                { surface?.Dispose(); _entries.Remove(found); return false; }
            }
            else { ++Hits; if (found.Bounds.Location != bounds.Location) ++TranslatedHits; }
            native.DrawImageUnscaled(found.Surface, bounds.X, bounds.Y);
            Sprites += sprites.Count;
            return true;
        }
        // A whole-pixel move preserves the sampling phase; fractional moves are misses.
        // The original destination sizes and fractional local coordinates must compare exactly.
        private static bool SamePhase(RectangleF a, Rectangle ab, RectangleF b, Rectangle bb) =>
            a.Width == b.Width && a.Height == b.Height &&
            a.X - ab.X == b.X - bb.X && a.Y - ab.Y == b.Y - bb.Y &&
            (double)b.X - a.X == (double)bb.X - ab.X &&
            (double)b.Y - a.Y == (double)bb.Y - ab.Y;
        private void RemoveAt(int index)
        {
            var item = _entries[index];
            if (item.Surface != null) _bytes -= (long)item.Surface.Width * item.Surface.Height * 4;
            item.Dispose(); _entries.RemoveAt(index);
        }
        public void Dispose()
        {
            foreach (var entry in _entries) entry.Dispose();
            _entries.Clear(); _map = null; _bytes = 0;
        }
    }
}
