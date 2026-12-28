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

    internal interface IGpuGroundPrewarm
    {
        bool PrepareOptional(Bitmap source, bool request = true, bool directional = false);
        void MarkSuperseded(Bitmap source);
        void ProtectFallback(Bitmap source);
    }

    internal interface IGpuGroundHybridGfx
    {
        bool TryDrawHybrid(Bitmap source, RectangleF destination, System.Drawing.Drawing2D.InterpolationMode mode,
            System.Drawing.Drawing2D.PixelOffsetMode pixel, bool sourceCopy, Bitmap backup, out bool usedBackup);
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
        private readonly GpuGroundChunkRecovery recovery = new();
        private bool recoveryEnabled;
        internal long Drawn { get; private set; }
        internal long Deferred { get; private set; }

        internal string CacheReport => $"cacheBytes={cache.Bytes} hits={cache.Hits} misses={cache.Misses} uploads={cache.Uploads} evictions={cache.Evictions} deferrals={cache.Deferrals} pending={cache.Pending} cacheLimit={cache.Limit} protectedDeferrals={cache.ProtectedDeferrals} unsupportedDeferrals={cache.UnsupportedDeferrals} budgetDeferrals={cache.BudgetDeferrals} uploadFailures={cache.UploadFailures} drainMs={cache.LastUploadMs:F2} drainInspected={cache.LastDrainInspected} drainAttempted={cache.LastDrainAttempted} drainUploaded={cache.LastDrainUploaded} adaptiveUploads={cache.AdaptiveUploads} optionalRequests={cache.OptionalRequests} optionalResident={cache.OptionalResidentHits} optionalCold={cache.OptionalColdQueries} hybridDraws={recovery.Draws} hybridCacheHits={recovery.CacheHits} hybridFullHits={recovery.FullCacheHits} hybridUploadAvoided={recovery.UploadBytesAvoided} hybridBytes={recovery.Bytes} hybridRejects={recovery.Rejects} hybridMs={recovery.Milliseconds:F2} hybridFrameAttempts={recovery.FrameDraws} hybridCacheGpuBytes={recovery.AllocatedBytes} hybridHealth=[{recovery.HealthReport}] optionalUploads={cache.OptionalUploads} directionalRequests={cache.DirectionalRequests} directionalUploads={cache.DirectionalUploads} directionalPressureSkips={cache.DirectionalPressureSkips} supersededEvictions={cache.SupersededEvictions} speculativeEvictions={cache.SpeculativeEvictions}";
        internal GpuGroundBatch(long limitBytes = 256L * 1024 * 1024, long uploadBytes = 8L * 1024 * 1024, int maxUploads = 2, bool trackVersions = false)
        {
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            cache = new GpuGroundTextureCache(limitBytes, uploadBytes, maxUploads, trackVersions);
            try { batch = new GlSpriteBatch(); }
            catch { cache.Dispose(); throw; }
        }

        private void Check()
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundBatch));
            if (!domain.IsCurrent) throw new InvalidOperationException("Owning GL context required");
        }

        internal void Begin(int width, int height, bool warming = false, bool allowRecovery = false)
        {
            Check();
            if (active) throw new InvalidOperationException("Already active");
            cache.BeginFrame();
            recoveryEnabled = allowRecovery;
            recovery.Begin(width,height,warming);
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

        internal bool TryDrawHybrid(Bitmap source, RectangleF dest, System.Drawing.Drawing2D.InterpolationMode mode,
            System.Drawing.Drawing2D.PixelOffsetMode pixel, bool sourceCopy, Bitmap backup, out bool usedBackup)
        {
            usedBackup = false;
            if (TryDrawGround(source, dest)) return true;
            if (recoveryEnabled && recovery.TryDraw(source,dest,mode,pixel,DrawExternalRegion))
            { Drawn++; return true; }
            // No recovery after an actual raster/GL failure; rejected frame is
            // discarded wholesale. A budget-only miss may keep resident LOD.
            if (recoveryEnabled && !recovery.Faulted && backup != null && TryDrawGround(backup,dest))
            { usedBackup = true; return true; }
            return false;
        }

        internal bool PrepareRequired(Bitmap image)
        {
            Check();
            if (!active) throw new InvalidOperationException("Begin required");
            return cache.TryGet(image, out var handle) && handle.TryGetCurrentName(out _);
        }

        internal void DrawExternal(uint texture, RectangleF destination, bool bottomLeft)
        {
            DrawExternalRegion(texture, destination, bottomLeft ? new RectangleF(0, 1, 1, -1) : new RectangleF(0, 0, 1, 1));
        }

        internal void DrawExternalActor(uint texture, RectangleF destination, RectangleF uv, int cell, ActorGpuStyle style)
        {
            Check();
            if (!active || texture == 0) throw new InvalidOperationException("External actor unavailable");
            batch.Flush();
            try { batch.DrawActor(texture, destination, uv, cell, style.R, style.G, style.B); }
            finally { Gl.BindTexture(Gl.TEXTURE_2D, 0); }
        }

        internal void DrawExternalRegion(uint texture, RectangleF destination, RectangleF uv)
        {
            Check();
            if (!active || texture == 0) throw new InvalidOperationException("External texture unavailable");
            batch.Flush();
            try
            {
                batch.Add(texture, destination, uv);
                batch.Flush();
            }
            finally { Gl.BindTexture(Gl.TEXTURE_2D, 0); }
        }

        // After the full preflight only cache hits occur; uploads/evictions are
        // deferred to End. Adjacent identical textures can share a VBO submission.
        internal bool DrawPreparedWorldSprites(System.Collections.Generic.IReadOnlyList<WorldGpuSprite> sprites,
            float dx, float dy)
        {
            Check();
            if (!active) throw new InvalidOperationException("Begin required");
            try
            {
                Bitmap previous = null;
                uint name = 0;
                bool bottomLeft = false;
                foreach (var sprite in sprites)
                {
                    if (previous == null || !ReferenceEquals(previous, sprite.Image))
                    {
                        if (!cache.TryGet(sprite.Image, out var handle) || !handle.TryGetCurrentName(out name))
                            return false;
                        previous = sprite.Image;
                        bottomLeft = handle.BottomLeftOrigin;
                    }
                    var dest = sprite.Destination; dest.Offset(dx, dy);
                    batch.Add(name, dest, bottomLeft ? new RectangleF(0, 1, 1, -1) : new RectangleF(0, 0, 1, 1));
                    ++Drawn;
                }
                return true;
            }
            finally { batch.Flush(); Gl.BindTexture(Gl.TEXTURE_2D, 0); }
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

        internal bool PrepareOptional(Bitmap source, bool request = true, bool directional = false) => cache.PrepareOptional(source, request, directional);
        internal void MarkSuperseded(Bitmap source) => cache.MarkSuperseded(source);
        internal void ProtectFallback(Bitmap source) => cache.ProtectFallback(source);

        internal void Remove(Bitmap source)
        {
            Check();
            batch.Flush();
            cache.Remove(source);
        }

        internal int LastRequiredUploaded => cache.LastRequiredUploaded;
        internal bool LastRequiredPending => cache.LastRequiredPending;
        internal bool LastRequiredBoost => cache.LastRequiredBoost;

        internal void End(bool warming = false, bool boostRequired = false, bool drainUploads = true)
        {
            Check();
            if (!active) return;
            try
            {
                batch.End();
                Gl.BindTexture(Gl.TEXTURE_2D, 0);
                if (drainUploads) cache.DrainUploads(warming, boostRequired);
            }
            finally { active = false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            Check();
            End();
            try { batch.Dispose(); }
            finally { try { recovery.Dispose(); } finally { cache.Dispose(); domain.Invalidate(); disposed = true; } }
        }
    }
}
