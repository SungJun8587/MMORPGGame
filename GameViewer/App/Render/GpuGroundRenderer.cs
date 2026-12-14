using System;
using System.Drawing;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // Offscreen ground pass only. Caller must own the current GL context,
    // flush external draws, and restore GL state after this pass.
    // Caller must establish color write mask, additive blend equation,
    // texture unit 0 sampler, fill polygon mode and disable other interfering states.
    // No CPU drawing inside the callback. On false, redraw ALL ground on CPU.
    internal sealed class GpuGroundRenderer : IGpuGroundGfx, IDisposable
    {
        private readonly GpuGroundFramebuffer target;
        private readonly GpuGroundBatch batch;
        private bool active, failed, disposed;
        internal long CompletedPasses { get; private set; }
        internal long RejectedPasses { get; private set; }
        internal long Drawn => batch.Drawn;
        internal long Deferred => batch.Deferred;

        internal string CacheReport => batch.CacheReport;
        internal GpuGroundRenderer(long limitBytes = 128L * 1024 * 1024, long uploadBytes = 8L * 1024 * 1024, int maxUploads = 2)
        {
            target = new GpuGroundFramebuffer();
            try { batch = new GpuGroundBatch(limitBytes, uploadBytes, maxUploads); }
            catch { target.Dispose(); throw; }
        }

        // Callback returns false if any required ground operation is unsupported.
        // Texture is borrowed until next pass/resize/disposal.
        internal bool TryRender(int width, int height,
            Func<IGpuGroundGfx, bool> draw, out GpuTextureHandle texture)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundRenderer));
            if (active) throw new InvalidOperationException("Nested ground pass");
            if (draw == null) throw new ArgumentNullException(nameof(draw));
            texture = null;
            if (!target.TryBegin(width, height))
            {
                RejectedPasses++;
                return false;
            }
            bool started = false, success = false;
            active = true;
            failed = false;
            try
            {
                Gl.Viewport(0, 0, width, height);
                Gl.Disable(Gl.SCISSOR_TEST);
                Gl.Disable(Gl.DEPTH_TEST);
                Gl.Disable(Gl.CULL_FACE);
                Gl.ActiveTexture(Gl.TEXTURE0);
                Gl.BindTexture(Gl.TEXTURE_2D, 0);
                Gl.ClearColor(0f, 0f, 0f, 0f);
                Gl.Clear(Gl.COLOR_BUFFER_BIT);
                Gl.Enable(Gl.BLEND);
                Gl.BlendFunc(Gl.ONE, Gl.ONE_MINUS_SRC_ALPHA);
                batch.Begin(width, height);
                started = true;
                success = draw(this) && !failed;
            }
            finally
            {
                try { if (started) batch.End(); }
                finally
                {
                    active = false;
                    target.End();
                }
            }
            if (!success || Gl.GetError() != 0 || !target.TryGetTexture(out texture))
            {
                texture = null;
                RejectedPasses++;
                return false;
            }
            CompletedPasses++;
            return true;
        }

        public bool TryDrawGround(Bitmap source, RectangleF destination)
        {
            if (!active) throw new InvalidOperationException("Ground pass required");
            // Continue warming other textures even if one draw was deferred.
            bool ok = batch.TryDrawGround(source, destination);
            if (!ok) failed = true;
            return ok;
        }

        internal void Remove(Bitmap source)
        {
            if (active) throw new InvalidOperationException("Remove outside ground pass");
            batch.Remove(source);
        }

        public void Dispose()
        {
            if (disposed) return;
            if (active) throw new InvalidOperationException("Ground pass active");
            try { batch.Dispose(); }
            finally { target.Dispose(); disposed = true; }
        }
    }
}
