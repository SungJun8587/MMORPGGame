using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using Core.Gfx;

namespace GameViewer.App.Render
{
    // Owns immutable ground textures in one WGL context. Not a renderer.
    // Create, use and dispose on the owning render thread with its context current.
    internal sealed class GpuGroundTextureCache : IDisposable
    {
        private sealed class Entry
        {
            internal WeakReference<Bitmap> Source;
            internal uint Name;
            internal int Version;
            internal long Bytes;
            internal long LastUsedPass;
            internal bool Superseded;
            internal bool Speculative;
            internal GpuTextureHandle Handle;
        }
        private readonly GpuTextureDomain domain;
        private ConditionalWeakTable<Bitmap, LinkedListNode<Entry>> entries = new();
        private readonly LinkedList<Entry> lru = new();
        private readonly long limit;
        private readonly bool trackVersions;
        private readonly int maxSize;
        private readonly long uploadLimit;
        private readonly int maxUploads;
        private sealed class PendingRequest
        {
            internal long LastRequestedPass;
            internal long RequiredPass = -1;
            internal long VisibleOptionalPass = -1;
            internal WeakReference<Bitmap> Source;
        }
        private readonly Queue<PendingRequest> pending = new();
        private readonly List<PendingRequest> requiredFirst = new();
        private readonly List<PendingRequest> directionalRequests = new();
        private ConditionalWeakTable<Bitmap, PendingRequest> pendingSet = new();
        internal int Pending => pending.Count;
        // UC08CD18: per-drain work counters for diagnosing frame stalls.
        internal int LastDrainInspected { get; private set; }
        internal int LastDrainAttempted { get; private set; }
        internal int LastDrainUploaded { get; private set; }
        internal int LastRequiredUploaded { get; private set; }
        internal bool LastRequiredPending { get; private set; }
        internal bool LastRequiredBoost { get; private set; }
        private long pass;
        private bool requiredOutstanding;
        private long frameUploadLimit;
        private int frameMaxUploads;
        internal long OptionalRequests { get; private set; }
        internal long OptionalResidentHits { get; private set; }
        internal long OptionalColdQueries { get; private set; }
        internal long OptionalUploads { get; private set; }
        internal long DirectionalUploads { get; private set; }
        internal long DirectionalRequests { get; private set; }
        internal long DirectionalPressureSkips { get; private set; }
        internal long SupersededEvictions { get; private set; }
        internal long SpeculativeEvictions { get; private set; }
        internal long ProtectedDeferrals { get; private set; }
        internal long UnsupportedDeferrals { get; private set; }
        internal long BudgetDeferrals { get; private set; }
        internal long UploadFailures { get; private set; }
        internal long Limit => limit;
        private int uploads;
        private int adaptiveUploads;
        private int fastPasses;
        private double uploadAverageMs;
        internal double LastUploadMs { get; private set; }
        internal int AdaptiveUploads => adaptiveUploads;
        private long uploadBytes;
        private bool disposed;
        internal long Bytes { get; private set; }
        internal long Hits { get; private set; }
        internal long Misses { get; private set; }
        internal long Deferrals { get; private set; }
        internal long Evictions { get; private set; }
        internal long Uploads { get; private set; }

        internal GpuGroundTextureCache(long limitBytes = 256L * 1024 * 1024, long uploadLimitBytes = 8L * 1024 * 1024, int maxUploadsPerFrame = 2, bool trackVersions = false)
        {
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            if (limitBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limitBytes));
            limit = limitBytes;
            this.trackVersions = trackVersions;
            if (uploadLimitBytes <= 0 || maxUploadsPerFrame <= 0)
                throw new ArgumentOutOfRangeException(nameof(uploadLimitBytes));
            uploadLimit = uploadLimitBytes;
            maxUploads = maxUploadsPerFrame;
            adaptiveUploads = maxUploads;
            Gl.GetIntegerv(0x0D33u, out int size);
            maxSize = size;
        }
        private void Check()
        {
            if (disposed) throw new ObjectDisposedException(nameof(GpuGroundTextureCache));
            if (!domain.IsCurrent) throw new InvalidOperationException("Owning GL context required");
        }
        internal void BeginFrame()
        {
            Check();
            pass++;
            LastRequiredUploaded = 0;
            LastRequiredPending = false;
            LastRequiredBoost = false;
            // Retain recent, unprocessed requests so a small upload budget cannot
            // starve textures that appear late in the authored draw order.
            // Weak references avoid extending the lifetime of CPU bitmaps.
            int pendingCount = pending.Count;
            for (int i = 0; i < pendingCount; i++)
            {
                var request = pending.Dequeue();
                if (!request.Source.TryGetTarget(out var source) ||
                    !pendingSet.TryGetValue(source, out var current) || !ReferenceEquals(current, request)) continue;
                if (request.LastRequestedPass < pass - 2 ||
                    entries.TryGetValue(source, out _))
                {
                    pendingSet.Remove(source);
                }
                else pending.Enqueue(request);
            }
            uploads = 0;
            uploadBytes = 0;
            requiredOutstanding = false;
            var node = lru.First;
            while (node != null)
            {
                var next = node.Next;
                if (!node.Value.Source.TryGetTarget(out _)) RemoveNode(node);
                node = next;
            }
        }
        // Source must remain immutable. Remove before modifying or disposing it.
        // Handles are borrowed until the next cache operation; draw immediately.
        internal bool TryGet(Bitmap source, out GpuTextureHandle handle)
        {
            Check();
            handle = null;
            if (source == null) return false;
            if (entries.TryGetValue(source, out var node) && trackVersions &&
                node.Value.Version != GfxImages.Version(source))
                RemoveNode(node);
            if (entries.TryGetValue(source, out node))
            {
                node.Value.LastUsedPass = pass;
                node.Value.Superseded = false;
                node.Value.Speculative = false;
                lru.Remove(node);
                lru.AddLast(node);
                handle = node.Value.Handle;
                Hits++;
                return true;
            }
            Misses++;
            Deferrals++;
            requiredOutstanding = true;
            Request(source, true);
            return false;
        }

        private void Request(Bitmap source, bool required, bool directional = false)
        {
            if (!pendingSet.TryGetValue(source, out var request))
            {
                request = new PendingRequest { Source = new WeakReference<Bitmap>(source) };
                pendingSet.Add(source, request);
                pending.Enqueue(request);
            }
            request.LastRequestedPass = pass;
            if (required) request.RequiredPass = pass;
            else if (!directional) request.VisibleOptionalPass = pass;
        }

        // Query/prewarm only: a miss must not reject a valid draw using the preview.
        internal bool PrepareOptional(Bitmap source, bool request = true, bool directional = false)
        {
            Check();
            if (source == null) return false;
            if (entries.TryGetValue(source, out var resident))
            {
                if (!directional) resident.Value.Speculative = false;
                else if (resident.Value.Speculative)
                {
                    // A texture still ahead of the current motion is not stale.
                    resident.Value.LastUsedPass = pass;
                    lru.Remove(resident); lru.AddLast(resident);
                }
                ++OptionalResidentHits; return true;
            }
            ++OptionalColdQueries;
            if (request) { ++OptionalRequests; if (directional) ++DirectionalRequests; Request(source, false, directional); }
            return false;
        }

        // A resident preview remains reclaimable once no visible cold full
        // texture needs it. It need not be actually drawn to protect coverage.
        internal void ProtectFallback(Bitmap source)
        {
            Check();
            if (source != null && entries.TryGetValue(source, out var node))
            {
                node.Value.LastUsedPass = pass;
                node.Value.Superseded = false;
                node.Value.Speculative = false;
                lru.Remove(node); lru.AddLast(node);
            }
        }

        internal void MarkSuperseded(Bitmap source)
        {
            Check();
            if (source != null && entries.TryGetValue(source, out var node))
                node.Value.Superseded = true;
        }

        // Drain recent requests fairly across frames. The caller may replay a complete
        // visible pass once; otherwise the CPU fallback owns a rejected frame.
        internal void DrainUploads(bool warming = false, bool boostRequired = false)
        {
            Check();
            long start = Stopwatch.GetTimestamp();
            int inspected = 0;
            LastDrainInspected = 0;
            LastDrainAttempted = 0;
            LastDrainUploaded = 0;
            int count = pending.Count;
            if (count > 1)
            {
                // Put visible mandatory work ahead of optional LOD/prefetch
                // requests even when the inspection cap is reached.
                requiredFirst.Clear();
                for (int i = 0; i < count; ++i)
                {
                    var request = pending.Dequeue();
                    if (request.RequiredPass == pass) requiredFirst.Add(request);
                    else pending.Enqueue(request);
                }
                int optionalCount = pending.Count;
                foreach (var request in requiredFirst) pending.Enqueue(request);
                // Visible optional LOD upgrades precede predictive requests.
                // Only current-pass requests are eligible; direction changes never
                // upload stale work queued on a preceding pass.
                directionalRequests.Clear();
                for (int i = 0; i < optionalCount; ++i)
                {
                    var request = pending.Dequeue();
                    if (request.VisibleOptionalPass == pass) pending.Enqueue(request);
                    else directionalRequests.Add(request);
                }
                foreach (var request in directionalRequests) pending.Enqueue(request);
                directionalRequests.Clear();
                requiredFirst.Clear();
            }
            var cfg = GameViewer.Core.Config.EngineConfig.Current.Graphics;
            frameMaxUploads = warming ? GameViewer.Core.Logic.RenderWorkPolicy.GroundWarmupUploads(maxUploads, cfg.GpuGroundWarmupMaxUploadsPerFrame) : adaptiveUploads;
            frameUploadLimit = warming ? GameViewer.Core.Logic.RenderWorkPolicy.GroundWarmupBytes(uploadLimit, cfg.GpuGroundWarmupUploadBudgetMiB) : uploadLimit;
            double timeBudget = GameViewer.Core.Logic.RenderWorkPolicy.GroundUploadMs(warming, cfg.GpuGroundWarmupUploadBudgetMs);
            // RP91: only rejected visible mandatory work can borrow a small
            // warmup allowance. Never boost LOD/predictive uploads or pressure.
            LastRequiredBoost = !warming && boostRequired && requiredOutstanding &&
                Bytes < limit * 9 / 10;
            if (LastRequiredBoost)
            {
                frameMaxUploads = Math.Max(frameMaxUploads, Math.Min(3, cfg.GpuGroundWarmupMaxUploadsPerFrame));
                frameUploadLimit = Math.Max(frameUploadLimit, Math.Clamp(cfg.GpuGroundWarmupUploadBudgetMiB, 4, 12) * 1048576L);
                timeBudget = Math.Max(timeBudget, Math.Min(3.5,
                    GameViewer.Core.Logic.RenderWorkPolicy.GroundUploadMs(true, cfg.GpuGroundWarmupUploadBudgetMs)));
            }
            try
            {
                while (inspected < Math.Min(count, warming ? 128 : 64) && pending.Count != 0)
                {
                    if (uploads >= frameMaxUploads || uploadBytes >= frameUploadLimit) break;
                    if (uploads > 0 && ElapsedMs(start) >= timeBudget) break;
                    // Rotate deferred work to the tail instead of always retrying
                    // the same first few textures in every frame.
                    ++inspected;
                    var request = pending.Dequeue();
                    if (!request.Source.TryGetTarget(out var source) ||
                        !pendingSet.TryGetValue(source, out var current) || !ReferenceEquals(current, request)) continue;
                    if (entries.TryGetValue(source, out _))
                    {
                        pendingSet.Remove(source);
                        continue;
                    }
                    if (request.LastRequestedPass < pass - 2)
                    {
                        pendingSet.Remove(source);
                        continue;
                    }
                    bool required = request.RequiredPass == pass;
                    if (!GameViewer.Core.Logic.RenderWorkPolicy.CanUploadGroundRequest(
                        request.LastRequestedPass, pass, required, requiredOutstanding))
                    { pending.Enqueue(request); continue; }
                    // A speculative offscreen chunk must not evict a useful visible
                    // texture merely to fill the last few MiB of the cache.
                    bool directional = !required && request.VisibleOptionalPass != pass;
                    if (directional && !CanAdmitDirectional((long)source.Width * source.Height * 4))
                    {
                        ++DirectionalPressureSkips;
                        pendingSet.Remove(source);
                        continue;
                    }
                    bool uploaded = false;
                    LastDrainAttempted++;
                    try { uploaded = TryUpload(source, out _, required, directional); }
                    catch (ArgumentException) { Deferrals++; }
                    if (uploaded)
                    {
                        LastDrainUploaded++;
                        if (required) ++LastRequiredUploaded;
                        if (!required)
                        {
                            OptionalUploads++;
                            if (request.VisibleOptionalPass != pass) DirectionalUploads++;
                        }
                        pendingSet.Remove(source);
                    }
                    else pending.Enqueue(request);
                }
            }
            finally
            {
                if (boostRequired && requiredOutstanding)
                    foreach (var request in pending)
                        if (request.RequiredPass == pass &&
                            request.Source.TryGetTarget(out var source) &&
                            pendingSet.TryGetValue(source, out var current) &&
                            ReferenceEquals(current, request) && !entries.TryGetValue(source, out _))
                        { LastRequiredPending = true; break; }
                LastDrainInspected = Math.Min(inspected, count);
                LastUploadMs = ElapsedMs(start);
                if (!warming && uploads > 0)
                {
                    uploadAverageMs = uploadAverageMs == 0 ? LastUploadMs :
                        uploadAverageMs * .8 + LastUploadMs * .2;
                    if (LastUploadMs > 4.0 || uploadAverageMs > 3.0)
                    {
                        adaptiveUploads = Math.Max(1, adaptiveUploads / 2);
                        fastPasses = 0;
                    }
                    else if (LastUploadMs < 1.5 && uploadAverageMs < 2.0 &&
                             uploads >= adaptiveUploads)
                    {
                        if (++fastPasses >= 8)
                        {
                            adaptiveUploads = Math.Min(maxUploads, adaptiveUploads + 1);
                            fastPasses = 0;
                        }
                    }
                    else fastPasses = 0;
                }
            }
        }

        private static double ElapsedMs(long start) =>
            (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        // RP99: reserve up to 16 MiB for visible requests; never reduce the mandatory cache limit.
        private long DirectionalLimit => limit - Math.Min(16L * 1048576, limit / 8);
        private bool CanAdmitDirectional(long bytes)
        {
            if (bytes <= 0 || bytes > DirectionalLimit) return false;
            long needed = Math.Max(0L, Bytes - (DirectionalLimit - bytes));
            if (needed == 0) return true;
            // Only retired LOD previews or unused directional textures older than four passes.
            for (var node = lru.First; node != null; node = node.Next)
                if (CanReclaimDirectional(node.Value) &&
                    GameViewer.Core.Logic.RenderWorkPolicy.GroundEvictionEligible(node.Value.LastUsedPass, pass))
                {
                    needed -= node.Value.Bytes;
                    if (needed <= 0) return true;
                }
            return false;
        }

        private bool CanReclaimDirectional(Entry entry) =>
            entry.Superseded || (entry.Speculative && entry.LastUsedPass < pass - 4);

        private bool TryUpload(Bitmap source, out GpuTextureHandle handle, bool requiredRequest, bool directional)
        {
            handle = null;
            int w = source.Width, h = source.Height;
            long bytes = (long)w * h * 4;
            if (w <= 0 || h <= 0 || w > maxSize || h > maxSize ||
                bytes > limit || !GameViewer.Core.Logic.RenderWorkPolicy.GroundChunkFitsUpload(bytes, frameUploadLimit, requiredRequest) ||
                source.PixelFormat != PixelFormat.Format32bppPArgb)
            {
                UnsupportedDeferrals++;
                Deferrals++;
                return false;
            }
            if (uploads >= frameMaxUploads || (uploads > 0 && uploadBytes + bytes > frameUploadLimit))
            {
                BudgetDeferrals++;
                Deferrals++;
                return false;
            }
            // UC08CD17: reject a protected-capacity miss before LockBits and GL
            // state queries. A rejected request stays queued for a later pass.
            // Do not evict a texture used in this or the preceding pass.
            long effectiveLimit = directional ? DirectionalLimit : limit;
            if (bytes > effectiveLimit) return false;
            long required = Math.Max(0L, Bytes - (effectiveLimit - bytes));
            if (required != 0)
            {
                long reclaimable = 0;
                for (var candidate = lru.First; candidate != null && reclaimable < required;
                     candidate = candidate.Next)
                {
                    if ((!directional || CanReclaimDirectional(candidate.Value)) && GameViewer.Core.Logic.RenderWorkPolicy.GroundEvictionEligible(candidate.Value.LastUsedPass, pass))
                        reclaimable += candidate.Value.Bytes;
                }
                if (reclaimable < required)
                {
                    ProtectedDeferrals++;
                    Deferrals++;
                    return false;
                }
            }
            // Charge attempts, not only successful uploads.
            uploads++;
            uploadBytes += bytes;
            // Abort this upload on a pre-existing GL error (GetError consumes it).
            if (Gl.GetError() != 0) { UploadFailures++; return false; }
            Gl.GetIntegerv(0x8069u, out int binding);
            foreach (var e in lru)
                if (e.Name == unchecked((uint)binding)) { UploadFailures++; return false; }
            Gl.GetIntegerv(0x88EFu, out int unpackBuffer);
            Gl.GetIntegerv(0x0CF5u, out int alignment);
            Gl.GetIntegerv(0x0CF2u, out int rowLength);
            Gl.GetIntegerv(0x0CF3u, out int skipRows);
            Gl.GetIntegerv(0x0CF4u, out int skipPixels);
            uint name = 0;
            BitmapData data = null;
            try
            {
                data = source.LockBits(new Rectangle(0,0,w,h),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                // Reject unusual stride rather than risk flipped/corrupt images.
                if (data.Stride != w * 4) { UnsupportedDeferrals++; return false; }
                // Evict retired previews first, unused directional textures second, then ordinary LRU.
                // Never remove the current/previous frame's textures in either sweep.
                for (int sweep = 0; sweep < (directional ? 2 : 3) && Bytes > effectiveLimit - bytes; sweep++)
                {
                    var victim = lru.First;
                    while (Bytes > effectiveLimit - bytes && victim != null)
                    {
                        var next = victim.Next;
                        if (GameViewer.Core.Logic.RenderWorkPolicy.GroundEvictionEligible(victim.Value.LastUsedPass, pass) &&
                            (sweep == 0 ? victim.Value.Superseded : sweep == 1 ? victim.Value.Speculative && (!directional || CanReclaimDirectional(victim.Value)) : true))
                        {
                            if (victim.Value.Superseded) SupersededEvictions++;
                            else if (victim.Value.Speculative) SpeculativeEvictions++;
                            RemoveNode(victim);
                            Evictions++;
                        }
                        victim = next;
                    }
                }
                name = Gl.GenTexture();
                if (name == 0) { UploadFailures++; return false; }
                Gl.BindBuffer(0x88ECu, 0);
                Gl.PixelStorei(0x0CF5, 4);
                Gl.PixelStorei(0x0CF2, 0);
                Gl.PixelStorei(0x0CF3, 0);
                Gl.PixelStorei(0x0CF4, 0);
                Gl.BindTexture(Gl.TEXTURE_2D, name);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, Gl.LINEAR);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, Gl.LINEAR);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, Gl.CLAMP_TO_EDGE);
                Gl.TexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, Gl.CLAMP_TO_EDGE);
                Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, w,h,0,
                    Gl.BGRA, Gl.UNSIGNED_BYTE, data.Scan0);
                if (Gl.GetError() != 0) { UploadFailures++; return false; }
                var entry = new Entry { Source=new WeakReference<Bitmap>(source), Name=name, Bytes=bytes, LastUsedPass=pass,
                    Version=trackVersions ? GfxImages.Version(source) : 0, Speculative=directional,
                    Handle=new GpuTextureHandle(domain,name,w,h,true,false) };
                entries.Add(source,lru.AddLast(entry));
                Bytes += bytes;
                Uploads++;
                handle = entry.Handle;
                name = 0;
                return true;
            }
            finally
            {
                if (data != null) source.UnlockBits(data);
                if (name != 0) Gl.DeleteTex(name);
                Gl.BindTexture(Gl.TEXTURE_2D, unchecked((uint)binding));
                Gl.BindBuffer(0x88ECu, unchecked((uint)unpackBuffer));
                Gl.PixelStorei(0x0CF5, alignment);
                Gl.PixelStorei(0x0CF2, rowLength);
                Gl.PixelStorei(0x0CF3, skipRows);
                Gl.PixelStorei(0x0CF4, skipPixels);
            }
        }
        private void RemoveNode(LinkedListNode<Entry> node)
        {
            var e = node.Value;
            e.Handle.Invalidate();
            Gl.DeleteTex(e.Name);
            if (e.Source.TryGetTarget(out var source)) entries.Remove(source);
            lru.Remove(node);
            Bytes -= e.Bytes;
        }
        internal void Remove(Bitmap source)
        {
            Check();
            pendingSet.Remove(source);
            if (entries.TryGetValue(source,out var node)) RemoveNode(node);
        }
        public void Dispose()
        {
            if (disposed) return;
            Check();
            while (lru.First != null) RemoveNode(lru.First);
            pending.Clear();
            pendingSet = new();
            domain.Invalidate();
            disposed = true;
        }
        // Only after the owning context has actually been destroyed.
        internal void AbandonDestroyedContext()
        {
            if (disposed) return;
            if (domain.IsCurrent) throw new InvalidOperationException("Context still current");
            pending.Clear();
            pendingSet = new();
            domain.Invalidate();
            entries = new ConditionalWeakTable<Bitmap, LinkedListNode<Entry>>();
            lru.Clear();
            Bytes = 0;
            disposed = true;
        }
    }
}
