using System;
using System.Drawing;
using GameViewer.App.Forest;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // Optional capability for a future GPU-backed IGfx. False means no pixels drawn.
    internal interface IGpuGroundGfx
    {
        bool TryDrawGround(Bitmap source, RectangleF destination);
    }

    internal interface IGpuGroundResidentGfx
    {
        void DrawResident(uint texture, RectangleF destination);
    }

    // Caller owns the current framebuffer, viewport, blend, depth and clip state.
    // Use premultiplied blending (ONE, ONE_MINUS_SRC_ALPHA), screen-space coordinates.
    // Flush external batches before calling; restore GL state before external draws.
    internal sealed class GpuGroundBatch : IDisposable, IGpuGroundGfx, IGpuGroundResidentGfx
    {
        private readonly GpuTextureDomain domain;
        private readonly GpuGroundTextureCache cache;
        private readonly GlSpriteBatch batch;
        private bool active, disposed;
        internal long Drawn { get; private set; }
        internal long Deferred { get; private set; }

        internal string CacheReport => $"cacheBytes={cache.Bytes} hits={cache.Hits} misses={cache.Misses} uploads={cache.Uploads} evictions={cache.Evictions} deferrals={cache.Deferrals} pending={cache.Pending} cacheLimit={cache.Limit} protectedDeferrals={cache.ProtectedDeferrals} unsupportedDeferrals={cache.UnsupportedDeferrals} budgetDeferrals={cache.BudgetDeferrals} uploadFailures={cache.UploadFailures} drainMs={cache.LastUploadMs:F2} drainInspected={cache.LastDrainInspected} drainAttempted={cache.LastDrainAttempted} drainUploaded={cache.LastDrainUploaded} adaptiveUploads={cache.AdaptiveUploads}";
        internal GpuGroundBatch(long limitBytes = 256L * 1024 * 1024, long uploadBytes = 8L * 1024 * 1024, int maxUploads = 2)
        {
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            cache = new GpuGroundTextureCache(limitBytes, uploadBytes, maxUploads);
            try { batch = new GlSpriteBatch(); }
            catch { cache.Dispose(); throw; }
        }

        private void Check()
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundBatch));
            if (!domain.IsCurrent) throw new InvalidOperationException("Owning GL context required");
        }

        internal void Begin(int width, int height)
        {
            Check();
            if (active) throw new InvalidOperationException("Already active");
            cache.BeginFrame();
            batch.Begin(width, height);
            Drawn = Deferred = 0;
            active = true;
        }

        internal bool TryDrawGround(Bitmap source, RectangleF destination)
        {
            Check();
            if (!active) throw new InvalidOperationException("Begin required");
            if (source == null || !float.IsFinite(destination.X) ||
                !float.IsFinite(destination.Y) || !float.IsFinite(destination.Width) ||
                !float.IsFinite(destination.Height) ||
                destination.Width <= 0 || destination.Height <= 0) return false;
            // A cache miss can evict a texture. Never retain queued borrowed handles.
            batch.Flush();
            if (!cache.TryGet(source, out var handle) ||
                !handle.TryGetCurrentName(out uint name))
            {
                Deferred++;
                return false;
            }
            var uv = handle.BottomLeftOrigin
                ? new RectangleF(0, 1, 1, -1)
                : new RectangleF(0, 0, 1, 1);
            batch.Add(name, destination, uv);
            batch.Flush();
            // Sprite batch leaves its borrowed texture bound. Release it before the next cache lookup.
            Gl.BindTexture(Gl.TEXTURE_2D, 0);
            Drawn++;
            return true;
        }

        // UC08B: draw an already resident, frame-borrowed RGBA texture.
        // The LOD coordinator can reclaim it as soon as this callback returns.
        internal void DrawResident(uint texture, RectangleF destination)
        {
            Check();
            if (!active) throw new InvalidOperationException("Begin required");
            if (texture == 0 || !float.IsFinite(destination.X) ||
                !float.IsFinite(destination.Y) || !float.IsFinite(destination.Width) ||
                !float.IsFinite(destination.Height) ||
                destination.Width <= 0 || destination.Height <= 0)
                throw new ArgumentException("Invalid resident ground draw.");
            batch.Flush();
            try
            {
                batch.Add(texture, destination, new RectangleF(0, 0, 1, 1));
                batch.Flush();
                Drawn++;
            }
            finally { Gl.BindTexture(Gl.TEXTURE_2D, 0); }
        }

        bool IGpuGroundGfx.TryDrawGround(Bitmap source, RectangleF destination)
            => TryDrawGround(source, destination);

        void IGpuGroundResidentGfx.DrawResident(uint texture, RectangleF destination)
            => DrawResident(texture, destination);

        internal void Remove(Bitmap source)
        {
            Check();
            batch.Flush();
            cache.Remove(source);
        }

        internal void End()
        {
            Check();
            if (!active) return;
            try
            {
                batch.End();
                Gl.BindTexture(Gl.TEXTURE_2D, 0);
                cache.DrainUploads();
            }
            finally { active = false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            Check();
            End();
            try { batch.Dispose(); }
            finally { cache.Dispose(); domain.Invalidate(); disposed = true; }
        }
    }
}
