using System;
using System.Drawing;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // Offscreen ground pass only. Caller must own the current GL context,
    // flush external draws, and restore GL state after this pass.
    // Caller must establish color write mask, additive blend equation,
    // texture unit 0 sampler, fill polygon mode and disable other interfering states.
    // Missing supported bitmap draws can rasterize a bounded screen-clipped chunk.
    // On unsupported operations or failed recovery, discard the pass and use GDI.
    internal sealed class GpuGroundRenderer : IGpuGroundGfx, IGpuGroundPrewarm, IGpuGroundHybridGfx, IDisposable
    {
        private readonly GpuGroundFramebuffer target;
        private readonly GpuGroundBatch batch;
        private bool active, failed, disposed;
        internal long CompletedPasses { get; private set; }
        internal long RejectedPasses { get; private set; }
        internal long Drawn => batch.Drawn;
        internal long Deferred => batch.Deferred;
        internal uint LastPassGlError { get; private set; } = uint.MaxValue;
        internal int LastRequiredUploaded => LastPassGlError == uint.MaxValue ? 0 : batch.LastRequiredUploaded;
        internal bool LastRequiredPending => batch.LastRequiredPending;
        internal bool LastRequiredBoost => LastPassGlError != uint.MaxValue && batch.LastRequiredBoost;

        internal string CacheReport => batch.CacheReport + $" fboAlloc={target.Allocations} fboReuse={target.Reuses} fboResizeReuse={target.ResizeReuses} fboBytes={target.Bytes}";
        internal GpuGroundRenderer(long limitBytes = 256L * 1024 * 1024, long uploadBytes = 8L * 1024 * 1024, int maxUploads = 2, bool trackVersions = false)
        {
            target = new GpuGroundFramebuffer();
            try { batch = new GpuGroundBatch(limitBytes, uploadBytes, maxUploads, trackVersions); }
            catch { target.Dispose(); throw; }
        }

        // Callback returns false if any required ground operation is unsupported.
        // Texture is borrowed until next pass/resize/disposal.
        internal bool TryRender(int width, int height,
            Func<IGpuGroundGfx, bool> draw, out GpuTextureHandle texture, bool warming = false, bool allowRecovery = false, bool boostUploads = false, bool drainUploads = true)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundRenderer));
            if (active) throw new InvalidOperationException("Nested ground pass");
            if (draw == null) throw new ArgumentNullException(nameof(draw));
            texture = null;
            LastPassGlError = uint.MaxValue;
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
                batch.Begin(width, height, warming, allowRecovery);
                started = true;
                success = draw(this) && !failed;
            }
            finally
            {
                try { if (started) batch.End(warming, boostUploads && !success, drainUploads); }
                finally
                {
                    active = false;
                    target.End();
                }
            }
            uint error = LastPassGlError = Gl.GetError();
            if (!success || error != 0 || !target.TryGetTexture(out texture))
            {
                texture = null;
                RejectedPasses++;
                return false;
            }
            CompletedPasses++;
            return true;
        }

        internal bool PrepareRequired(Bitmap image) => batch.PrepareRequired(image);
        internal void DrawExternal(uint texture, RectangleF dest, bool bottomLeft) =>
            batch.DrawExternal(texture, dest, bottomLeft);

        internal void DrawExternalActor(uint texture, RectangleF dest, RectangleF uv, int cell, ActorGpuStyle style) =>
            batch.DrawExternalActor(texture, dest, uv, cell, style);

        internal void DrawExternalRegion(uint texture, RectangleF dest, RectangleF uv) =>
            batch.DrawExternalRegion(texture, dest, uv);

        internal bool DrawPreparedWorldSprites(System.Collections.Generic.IReadOnlyList<WorldGpuSprite> sprites, float dx, float dy) =>
            batch.DrawPreparedWorldSprites(sprites, dx, dy);

        public bool TryDrawGround(Bitmap source, RectangleF destination)
        {
            if (!active) throw new InvalidOperationException("Ground pass required");
            // Continue warming other textures even if one draw was deferred.
            bool ok = batch.TryDrawGround(source, destination);
            if (!ok) failed = true;
            return ok;
        }

        bool IGpuGroundHybridGfx.TryDrawHybrid(Bitmap source, RectangleF destination,
            System.Drawing.Drawing2D.InterpolationMode mode, System.Drawing.Drawing2D.PixelOffsetMode pixel,
            bool sourceCopy, Bitmap backup, out bool usedBackup)
        {
            if (!active) throw new InvalidOperationException("Ground pass required");
            bool ok = batch.TryDrawHybrid(source,destination,mode,pixel,sourceCopy,backup,out usedBackup);
            if (!ok) failed = true;
            return ok;
        }

        bool IGpuGroundPrewarm.PrepareOptional(Bitmap source, bool request, bool directional)
        {
            if (!active) throw new InvalidOperationException("Ground pass required");
            return batch.PrepareOptional(source, request, directional);
        }

        void IGpuGroundPrewarm.MarkSuperseded(Bitmap source) => batch.MarkSuperseded(source);

        void IGpuGroundPrewarm.ProtectFallback(Bitmap source) => batch.ProtectFallback(source);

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
