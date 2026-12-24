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
    // The scratch texture is never cached or borrowed beyond the immediate flushed draw.
    internal sealed class GpuGroundChunkRecovery : IDisposable
    {
        private const int Side = 1024;
        private Bitmap scratch;
        private ImageAttributes wrap;
        private uint texture;
        private bool warming, faulted;
        private int width, height, count;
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
            count = 0; bytes = 0; elapsed = 0;
        }

        internal bool TryDraw(Bitmap source, RectangleF dest, InterpolationMode interpolation,
            PixelOffsetMode pixelOffset, Action<uint, RectangleF, RectangleF> draw)
        {
            if (faulted || source == null || width <= 0 || height <= 0 ||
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
            if (!RenderWorkPolicy.GroundRecoveryFits(w, h, count, bytes, elapsed, warming))
            { Rejects++; return false; }
            long start = Stopwatch.GetTimestamp();
            ++count;
            long amount = (long)w * h * 4;
            bytes += amount;
            try
            {
                scratch ??= new Bitmap(Side, Side, PixelFormat.Format32bppPArgb);
                if (wrap == null) { wrap = new ImageAttributes(); wrap.SetWrapMode(WrapMode.TileFlipXY); }
                using (var g = Graphics.FromImage(scratch))
                {
                    g.SetClip(new Rectangle(0, 0, w, h));
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.FillRectangle(Brushes.Transparent, 0, 0, w, h);
                    g.InterpolationMode = interpolation == InterpolationMode.Invalid ? InterpolationMode.HighQualityBilinear : interpolation;
                    g.PixelOffsetMode = pixelOffset == PixelOffsetMode.Invalid ? PixelOffsetMode.HighQuality : pixelOffset;
                    RectangleF local = dest; local.Offset(-l, -t);
                    g.DrawImage(source, Rectangle.Round(local), 0f, 0f, source.Width, source.Height, GraphicsUnit.Pixel, wrap);
                }

                if (!Upload(w, h)) { faulted = true; Rejects++; return false; }
                // The bitmap is already rasterized at final screen pixels.
                // Nearest and exact clipped UVs avoid a second filtering pass.
                draw(texture, new RectangleF(l,t,w,h), new RectangleF(0,0,w/(float)Side,h/(float)Side));
                if (Gl.GetError() != 0) { faulted = true; Rejects++; return false; }
                ++Draws; Bytes += amount;
                return true;
            }
            catch (Exception) { faulted = true; Rejects++; return false; }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                elapsed += ms; Milliseconds += ms;
            }
        }

        private bool Upload(int w, int h)
        {
            if (Gl.GetError() != 0) return false;
            Gl.GetIntegerv(0x0D33u, out int max);
            if (max < Side) return false;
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
                if (texture == 0)
                {
                    texture = Gl.GenTexture();
                    if (texture == 0) return false;
                    Gl.BindTexture(Gl.TEXTURE_2D, texture);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.NEAREST);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.NEAREST);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
                    Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                    Gl.PixelStorei(0x0CF2, 0);
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, Side, Side, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                    if (Gl.GetError() != 0) return false;
                }
                else Gl.BindTexture(Gl.TEXTURE_2D, texture);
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
            if (texture != 0) { Gl.DeleteTex(texture); texture = 0; }
        }
    }
}
