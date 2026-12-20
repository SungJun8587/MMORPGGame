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
            internal long Bytes;
            internal long LastUsedPass;
            internal GpuTextureHandle Handle;
        }
        private readonly GpuTextureDomain domain;
        private ConditionalWeakTable<Bitmap, LinkedListNode<Entry>> entries = new();
        private readonly LinkedList<Entry> lru = new();
        private readonly long limit;
        private readonly int maxSize;
        private readonly long uploadLimit;
        private readonly int maxUploads;
        private sealed class PendingRequest
        {
            internal long LastRequestedPass;
        }
        private readonly List<WeakReference<Bitmap>> pending = new();
        private ConditionalWeakTable<Bitmap, PendingRequest> pendingSet = new();
        internal int Pending => pending.Count;
        // UC08CD18: per-drain work counters for diagnosing frame stalls.
        internal int LastDrainInspected { get; private set; }
        internal int LastDrainAttempted { get; private set; }
        internal int LastDrainUploaded { get; private set; }
        private long pass;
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

        internal GpuGroundTextureCache(long limitBytes = 256L * 1024 * 1024, long uploadLimitBytes = 8L * 1024 * 1024, int maxUploadsPerFrame = 2)
        {
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            if (limitBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limitBytes));
            limit = limitBytes;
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
            // Retain recent, unprocessed requests so a small upload budget cannot
            // starve textures that appear late in the authored draw order.
            // Weak references avoid extending the lifetime of CPU bitmaps.
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                if (!pending[i].TryGetTarget(out var source) ||
                    !pendingSet.TryGetValue(source, out var request) ||
                    request.LastRequestedPass < pass - 2 ||
                    entries.TryGetValue(source, out _))
                {
                    if (source != null) pendingSet.Remove(source);
                    pending.RemoveAt(i);
                }
            }
            uploads = 0;
            uploadBytes = 0;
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
            if (entries.TryGetValue(source, out var node))
            {
                node.Value.LastUsedPass = pass;
                lru.Remove(node);
                lru.AddLast(node);
                handle = node.Value.Handle;
                Hits++;
                return true;
            }
            Misses++;
            Deferrals++;
            if (pendingSet.TryGetValue(source, out var request))
                request.LastRequestedPass = pass;
            else
            {
                pendingSet.Add(source, new PendingRequest { LastRequestedPass = pass });
                pending.Add(new WeakReference<Bitmap>(source));
            }
            return false;
        }

        // Drain recent requests fairly across frames. CPU fallback still owns the
        // failed frame; an upload only makes a subsequent GPU attempt eligible.
        internal void DrainUploads()
        {
            Check();
            long start = Stopwatch.GetTimestamp();
            int inspected = 0;
            LastDrainInspected = 0;
            LastDrainAttempted = 0;
            LastDrainUploaded = 0;
            int count = pending.Count;
            try
            {
                while (inspected++ < count && pending.Count != 0)
                {
                    if (uploads >= adaptiveUploads || uploadBytes >= uploadLimit) break;
                    if (uploads > 0 && ElapsedMs(start) >= 2.0) break;
                    // Rotate deferred work to the tail instead of always retrying
                    // the same first few textures in every frame.
                    var weak = pending[0];
                    pending.RemoveAt(0);
                    if (!weak.TryGetTarget(out var source) ||
                        !pendingSet.TryGetValue(source, out var request)) continue;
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
                    bool uploaded = false;
                    LastDrainAttempted++;
                    try { uploaded = TryUpload(source, out _); }
                    catch (ArgumentException) { Deferrals++; }
                    if (uploaded) { LastDrainUploaded++; pendingSet.Remove(source); }
                    else pending.Add(weak);
                }
            }
            finally
            {
                LastDrainInspected = Math.Min(inspected, count);
                LastUploadMs = ElapsedMs(start);
                if (uploads > 0)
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

        private bool TryUpload(Bitmap source, out GpuTextureHandle handle)
        {
            handle = null;
            int w = source.Width, h = source.Height;
            long bytes = (long)w * h * 4;
            if (w <= 0 || h <= 0 || w > maxSize || h > maxSize ||
                bytes > limit || bytes > uploadLimit ||
                source.PixelFormat != PixelFormat.Format32bppPArgb)
            {
                UnsupportedDeferrals++;
                Deferrals++;
                return false;
            }
            if (uploads >= maxUploads || uploadBytes + bytes > uploadLimit)
            {
                BudgetDeferrals++;
                Deferrals++;
                return false;
            }
            // UC08CD17: reject a protected-capacity miss before LockBits and GL
            // state queries. A rejected request stays queued for a later pass.
            // Do not evict a texture used in this or the preceding pass.
            long required = Math.Max(0L, Bytes - (limit - bytes));
            if (required != 0)
            {
                long reclaimable = 0;
                for (var candidate = lru.First; candidate != null && reclaimable < required;
                     candidate = candidate.Next)
                {
                    if (candidate.Value.LastUsedPass < pass - 1)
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
                var victim = lru.First;
                while (Bytes > limit - bytes && victim != null)
                {
                    var next = victim.Next;
                    if (victim.Value.LastUsedPass < pass - 1)
                    {
                        RemoveNode(victim);
                        Evictions++;
                    }
                    victim = next;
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
