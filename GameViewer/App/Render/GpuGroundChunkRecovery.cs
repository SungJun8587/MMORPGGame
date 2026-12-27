using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Core.Gfx;
using GameViewer.Core.Logic;

namespace GameViewer.App.Render
{
    // CPU raster per missing visible chunk, then insert in the same GPU painter order.
    // Bounded LRU of exact raster results; no borrowed handles escape the flushed draw.
    internal sealed class GpuGroundChunkRecovery : IDisposable
    {
        private const int Side = 1024;
        private Bitmap scratch;
        private ImageAttributes wrap;
        private sealed class CachedChunk
        {
            internal uint Texture;
            internal WeakReference<Bitmap> Source;
            internal int Version, Width, Height, CapacityWidth, CapacityHeight;
            internal bool Full;
            internal Rectangle Local;
            internal InterpolationMode Interpolation;
            internal PixelOffsetMode Pixel;
            internal long Used;
        }
        private const long CacheBudget = 8L * 1048576;
        private readonly CachedChunk[] cached = { new(), new(), new(), new(), new(), new() };
        private long sequence;
        internal long CacheHits { get; private set; }
        internal long AllocatedBytes
        {
            get { long sum=0; foreach(var entry in cached) sum+=(long)entry.CapacityWidth*entry.CapacityHeight*4; return sum; }
        }
        internal long FullCacheHits { get; private set; }
        internal long UploadBytesAvoided { get; private set; }
        private bool warming, faulted, dirty;
        private readonly GpuFeatureHealth health = new();
        internal string HealthReport => health.Report(Environment.TickCount64);
        private int width, height, count, rasterCount;
        private long bytes;
        private double elapsed;
        internal long Draws { get; private set; }
        internal long Bytes { get; private set; }
        internal long Rejects { get; private set; }
        internal double Milliseconds { get; private set; }
        internal int FrameDraws => count;
        internal bool Faulted => faulted;
        internal void Begin(int w, int h, bool warm)
        {
            width = w; height = h; warming = warm;
            count = rasterCount = 0; bytes = 0; elapsed = 0;
            faulted = false;
            if (dirty && health.CanTry(Environment.TickCount64))
            {
                try { ReleaseTextures(); dirty = false; }
                catch (Exception) { MarkFault(); }
            }
        }

        private void MarkFault()
        {
            faulted = dirty = true;
            foreach (var entry in cached) entry.Source = null;
            health.Fault(Environment.TickCount64);
        }

        internal bool TryDraw(Bitmap source, RectangleF dest, InterpolationMode interpolation,
            PixelOffsetMode pixelOffset, Action<uint, RectangleF, RectangleF> draw)
        {
            if (faulted || dirty || !health.CanTry(Environment.TickCount64) || source == null || width <= 0 || height <= 0 ||
                !float.IsFinite(dest.X) || !float.IsFinite(dest.Y) ||
                !float.IsFinite(dest.Width) || !float.IsFinite(dest.Height) ||
                dest.Width <= 0 || dest.Height <= 0 ||
                !float.IsFinite(dest.Right) || !float.IsFinite(dest.Bottom)) { Rejects++; return false; }
            if (!RenderWorkPolicy.GroundRecoverySourceCopyAligned(dest.X, dest.Y, dest.Width, dest.Height))
            { Rejects++; return false; }

            // Clamp before conversion; ignore only genuinely off-screen pixels.
            int l = (int)Math.Floor(Math.Clamp(dest.Left, 0f, width));
            int t = (int)Math.Floor(Math.Clamp(dest.Top, 0f, height));
            int r = (int)Math.Ceiling(Math.Clamp(dest.Right, 0f, width));
            int b = (int)Math.Ceiling(Math.Clamp(dest.Bottom, 0f, height));
            if (r <= l || b <= t) return true;
            int w = r - l, h = b - t;
            // Cached raster draws do not consume the CPU raster/upload budget.
            // Keep an independent hard draw cap and elapsed ceiling.
            if (count >= (warming ? 24 : 16) || elapsed >= (warming ? 12.0 : 6.0))
            { Rejects++; return false; }
            long start = Stopwatch.GetTimestamp();
            ++count;
            long amount = (long)w * h * 4;
            bool accepted = false, budgetRejected = false;
            try
            {
                // The original raster was computed for these exact source
                // pixels, translation-relative destination, clip and filter.
                // Full rasters can also reuse changed clipping; cropped entries require the exact clip.
                RectangleF local = dest; local.Offset(-l, -t);
                Rectangle raster = Rectangle.Round(local);
                int version = GfxImages.Version(source);
                var mode = interpolation == InterpolationMode.Invalid ? InterpolationMode.HighQualityBilinear : interpolation;
                var pixel = pixelOffset == PixelOffsetMode.Invalid ? PixelOffsetMode.HighQuality : pixelOffset;
                CachedChunk slot = null;
                foreach (var entry in cached)
                {
                    if (entry.Texture != 0 && entry.Source != null && entry.Source.TryGetTarget(out var prior) &&
                        ReferenceEquals(prior, source) && entry.Version == version &&
                        ((entry.Full && entry.Width == dest.Width && entry.Height == dest.Height) ||
                         (!entry.Full && entry.Width == w && entry.Height == h && entry.Local == raster)) &&
                        entry.Interpolation == mode && entry.Pixel == pixel)
                    {
                        float u = entry.Full ? (l-dest.X)/entry.CapacityWidth : 0f;
                        float v = entry.Full ? (t-dest.Y)/entry.CapacityHeight : 0f;
                        draw(entry.Texture, new RectangleF(l,t,w,h), new RectangleF(u,v,w/(float)entry.CapacityWidth,h/(float)entry.CapacityHeight));
                        if (Gl.GetError() != 0) { MarkFault(); Rejects++; return false; }
                        if (entry.Full) ++FullCacheHits;
                        entry.Used = ++sequence;
                        ++CacheHits; UploadBytesAvoided += amount;
                        ++Draws; Bytes += amount; accepted = true;
                        return true;
                    }
                    if (slot == null || (entry.Source == null && slot.Source != null) ||
                        ((entry.Source == null) == (slot.Source == null) && entry.Used < slot.Used)) slot = entry;
                }
                if (!RenderWorkPolicy.GroundRecoveryFits(w, h, rasterCount, bytes, elapsed, warming))
                { budgetRejected = true; Rejects++; return false; }
                ++rasterCount;
                bytes += amount;
                // Cache an unclipped raster only when its extra CPU/upload effort is bounded.
                // On a later integer camera translation, changing clip edges reuse the same pixels.
                bool full = dest.Width <= Side && dest.Height <= Side &&
                    (double)dest.Width*dest.Height <= (double)w*h*1.5 &&
                    RenderWorkPolicy.GroundRecoveryFits((int)dest.Width,(int)dest.Height,rasterCount-1,bytes-amount,elapsed,warming);
                int rw = full ? (int)dest.Width : w, rh = full ? (int)dest.Height : h;
                if (full) raster = new Rectangle(0,0,rw,rh);
                bytes += (long)rw*rh*4-amount;
                slot.Source = null; // failed upload must never leave a valid old key
                scratch ??= new Bitmap(Side, Side, PixelFormat.Format32bppPArgb);
                if (wrap == null) { wrap = new ImageAttributes(); wrap.SetWrapMode(WrapMode.TileFlipXY); }
                using (var g = Graphics.FromImage(scratch))
                {
                    g.SetClip(new Rectangle(0, 0, rw, rh));
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.FillRectangle(Brushes.Transparent, 0, 0, rw, rh);
                    g.InterpolationMode = mode;
                    g.PixelOffsetMode = pixel;
                    g.DrawImage(source, raster, 0f, 0f, source.Width, source.Height, GraphicsUnit.Pixel, wrap);
                }

                if (!Upload(rw, rh, slot)) { MarkFault(); Rejects++; return false; }
                // The bitmap is already rasterized at final screen pixels.
                // Nearest and exact clipped UVs avoid a second filtering pass.
                draw(slot.Texture, new RectangleF(l,t,w,h), new RectangleF(
                    full ? (l-dest.X)/slot.CapacityWidth : 0f, full ? (t-dest.Y)/slot.CapacityHeight : 0f,
                    w/(float)slot.CapacityWidth,h/(float)slot.CapacityHeight));
                if (Gl.GetError() != 0) { MarkFault(); Rejects++; return false; }
                slot.Source = new WeakReference<Bitmap>(source);
                slot.Version = version; slot.Width = rw; slot.Height = rh; slot.Local = raster; slot.Full = full;
                slot.Interpolation = mode; slot.Pixel = pixel; slot.Used = ++sequence;
                ++Draws; Bytes += (long)rw*rh*4; accepted = true;
                return true;
            }
            catch (Exception) { MarkFault(); Rejects++; return false; }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                elapsed += ms; Milliseconds += ms;
                if (!budgetRejected) health.Record(Environment.TickCount64, ms, accepted, warming ? 6.0 : 4.0);
            }
        }

        private static int Capacity(int size)
        {
            int capacity = 64;
            while (capacity < size && capacity < Side) capacity <<= 1;
            return capacity;
        }

        private bool Upload(int w, int h, CachedChunk slot)
        {
            if (Gl.GetError() != 0) return false;
            int allocatedW = Math.Max(slot.CapacityWidth, Capacity(w));
            int allocatedH = Math.Max(slot.CapacityHeight, Capacity(h));
            // Avoid cross-aspect growth: release a disproportionately large slot.
            if ((long)allocatedW*allocatedH > 2L*Capacity(w)*Capacity(h))
            {
                ReleaseSlot(slot);
                allocatedW=Capacity(w); allocatedH=Capacity(h);
            }
            long extra = (long)allocatedW*allocatedH*4-(long)slot.CapacityWidth*slot.CapacityHeight*4;
            while (AllocatedBytes + extra > CacheBudget)
            {
                CachedChunk oldest = null;
                foreach(var entry in cached)
                    if(entry != slot && entry.Texture != 0 && (oldest == null || entry.Used < oldest.Used)) oldest=entry;
                if (oldest == null) return false;
                ReleaseSlot(oldest);
            }
            Gl.GetIntegerv(0x0D33u, out int max);
            if (allocatedW < w || allocatedH < h || max < allocatedW || max < allocatedH) return false;
            Gl.GetIntegerv(0x8069u, out int bound);
            Gl.GetIntegerv(0x88EFu, out int unpack);
            Gl.GetIntegerv(0x0CF5u, out int alignment);
            Gl.GetIntegerv(0x0CF2u, out int rowLength);
            Gl.GetIntegerv(0x0CF3u, out int skipRows);
            Gl.GetIntegerv(0x0CF4u, out int skipPixels);
            BitmapData data = null;
            try
            {
                Gl.BindBuffer(0x88ECu, 0);
                Gl.PixelStorei(0x0CF5, 4);
                Gl.PixelStorei(0x0CF3, 0);
                Gl.PixelStorei(0x0CF4, 0);
                if (slot.Texture == 0)
                {
                    slot.Texture = Gl.GenTexture();
                    if (slot.Texture == 0) return false;
                    Gl.BindTexture(Gl.TEXTURE_2D, slot.Texture);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                }
                else Gl.BindTexture(Gl.TEXTURE_2D, slot.Texture);
                if (allocatedW != slot.CapacityWidth || allocatedH != slot.CapacityHeight)
                {
                    Gl.PixelStorei(0x0CF2, 0);
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, allocatedW, allocatedH, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                    if (Gl.GetError() != 0) return false;
                    slot.CapacityWidth = allocatedW; slot.CapacityHeight = allocatedH;
                }
                data = scratch.LockBits(new Rectangle(0,0,Side,Side), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                if (data.Stride != Side * 4) return false;
                Gl.PixelStorei(0x0CF2, Side);
                Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0,0,w,h,Gl.BGRA,Gl.UNSIGNED_BYTE,data.Scan0);
                return Gl.GetError() == 0;
            }
            finally
            {
                if (data != null) scratch.UnlockBits(data);
                Gl.BindTexture(Gl.TEXTURE_2D, unchecked((uint)bound));
                Gl.BindBuffer(0x88ECu, unchecked((uint)unpack));
                Gl.PixelStorei(0x0CF5, alignment);
                Gl.PixelStorei(0x0CF2, rowLength);
                Gl.PixelStorei(0x0CF3, skipRows);
                Gl.PixelStorei(0x0CF4, skipPixels);
            }
        }
        public void Dispose()
        {
            scratch?.Dispose(); scratch = null;
            wrap?.Dispose(); wrap = null;
            ReleaseTextures();
        }
        private static void ReleaseSlot(CachedChunk entry)
        {
            entry.Source = null; entry.Full = false;
            if (entry.Texture != 0) { Gl.DeleteTex(entry.Texture); entry.Texture = 0; }
            entry.Used = 0; entry.CapacityWidth = entry.CapacityHeight = 0;
        }
        private void ReleaseTextures()
        {
            foreach (var entry in cached)
            {
                entry.Source = null;
                if (entry.Texture != 0) { Gl.DeleteTex(entry.Texture); entry.Texture = 0; }
                entry.Used = 0; entry.CapacityWidth = entry.CapacityHeight = 0;
            }
        }
    }
}
