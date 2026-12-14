using System;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // Color-only target. All calls on the owning GL thread/context.
    // Caller owns viewport, clear, blend, scissor and draw state.
    internal sealed class GpuGroundFramebuffer : IDisposable
    {
        private const uint DrawTarget = 0x8CA9;
        private readonly GpuTextureDomain domain;
        private readonly long limit;
        private uint fbo, color;
        private GpuTextureHandle handle;
        private bool disposed, active, completed;
        private int previousDraw;
        internal int Width { get; private set; }
        internal int Height { get; private set; }
        internal long Bytes => (long)Width * Height * 4;
        internal long Allocations { get; private set; }
        internal long Reuses { get; private set; }

        internal GpuGroundFramebuffer(long limitBytes = 64L * 1024 * 1024)
        {
            if (limitBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limitBytes));
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            limit = limitBytes;
        }

        private void Check()
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundFramebuffer));
            if (!domain.IsCurrent) throw new InvalidOperationException("Owning GL context required");
        }

        internal bool TryEnsure(int w, int h)
        {
            Check();
            if (active) throw new InvalidOperationException("Ground pass active");
            Gl.GetIntegerv(0x0D33u, out int max);
            if (w <= 0 || h <= 0 || w > max || h > max ||
                (long)w * h > limit / 4) return false;
            if (fbo != 0 && Width == w && Height == h) { Reuses++; return true; }
            if (Gl.GetError() != 0) return false;
            Gl.GetIntegerv(0x8CA6u, out int draw);
            Gl.GetIntegerv(0x8CAAu, out int read);
            Gl.GetIntegerv(0x8069u, out int texture);
            Gl.GetIntegerv(0x88EFu, out int unpack);
            // Never delete an attachment currently bound by the caller.
            if (fbo != 0 && (unchecked((uint)draw) == fbo ||
                unchecked((uint)read) == fbo || unchecked((uint)texture) == color))
                return false;
            uint nextFbo = 0, nextColor = 0;
            try
            {
                nextFbo = Gl.GenFbo();
                nextColor = Gl.GenTexture();
                if (nextFbo == 0 || nextColor == 0) return false;
                Gl.BindBuffer(0x88ECu, 0);
                Gl.BindTexture(Gl.TEXTURE_2D, nextColor);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.LINEAR);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.LINEAR);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, w, h, 0,
                    Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                Gl.BindFramebuffer(DrawTarget, nextFbo);
                Gl.FramebufferTexture2D(DrawTarget, Gl.COLOR_ATTACHMENT0,
                    Gl.TEXTURE_2D, nextColor, 0);
                if (Gl.CheckFramebufferStatus(DrawTarget) != Gl.FRAMEBUFFER_COMPLETE ||
                    Gl.GetError() != 0) return false;
                var nextHandle = new GpuTextureHandle(domain, nextColor, w, h, true, true);
                Release();
                fbo = nextFbo; color = nextColor; handle = nextHandle;
                Width = w; Height = h; completed = false;
                nextFbo = nextColor = 0;
                Allocations++;
                return true;
            }
            finally
            {
                Gl.BindFramebuffer(DrawTarget, unchecked((uint)draw));
                Gl.BindTexture(Gl.TEXTURE_2D, unchecked((uint)texture));
                Gl.BindBuffer(0x88ECu, unchecked((uint)unpack));
                if (nextFbo != 0) Gl.DeleteFbo(nextFbo);
                if (nextColor != 0) Gl.DeleteTex(nextColor);
            }
        }

        // Contents are undefined until caller clears/draws. No nested passes.
        internal bool TryBegin(int w, int h)
        {
            if (!TryEnsure(w, h)) return false;
            Gl.GetIntegerv(0x8CA6u, out previousDraw);
            if (unchecked((uint)previousDraw) == fbo) return false;
            Gl.BindFramebuffer(DrawTarget, fbo);
            active = true; completed = false;
            return true;
        }

        internal void End()
        {
            Check();
            if (!active) throw new InvalidOperationException("No ground pass");
            Gl.BindFramebuffer(DrawTarget, unchecked((uint)previousDraw));
            active = false; completed = true;
        }

        // Borrowed until resize/disposal. Do not sample while attached for drawing.
        internal bool TryGetTexture(out GpuTextureHandle texture)
        {
            Check();
            texture = null;
            if (active || !completed || handle == null) return false;
            Gl.GetIntegerv(0x8CA6u, out int draw);
            if (unchecked((uint)draw) == fbo) return false;
            texture = handle;
            return true;
        }

        private void Release()
        {
            handle?.Invalidate(); handle = null;
            if (fbo != 0) Gl.DeleteFbo(fbo);
            if (color != 0) Gl.DeleteTex(color);
            fbo = color = 0; Width = Height = 0;
        }

        public void Dispose()
        {
            if (disposed) return;
            Check();
            if (active) End();
            Release();
            domain.Invalidate();
            disposed = true;
        }

        // Call only after the owning context has actually been destroyed.
        internal void AbandonDestroyedContext()
        {
            if (disposed) return;
            if (domain.IsCurrent) throw new InvalidOperationException("Context still current");
            handle?.Invalidate(); handle = null;
            domain.Invalidate();
            fbo = color = 0; Width = Height = 0;
            active = false; disposed = true;
        }
    }
}
