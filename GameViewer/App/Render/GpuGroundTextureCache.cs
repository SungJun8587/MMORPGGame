using System;
using System.Collections.Generic;
using System.Drawing;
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
            internal GpuTextureHandle Handle;
        }
        private readonly GpuTextureDomain domain;
        private ConditionalWeakTable<Bitmap, LinkedListNode<Entry>> entries = new();
        private readonly LinkedList<Entry> lru = new();
        private readonly long limit;
        private readonly int maxSize;
        private readonly long uploadLimit;
        private readonly int maxUploads;
        private int uploads;
        private long uploadBytes;
        private bool disposed;
        internal long Bytes { get; private set; }
        internal long Hits { get; private set; }
        internal long Misses { get; private set; }
        internal long Deferrals { get; private set; }
        internal long Evictions { get; private set; }
        internal long Uploads { get; private set; }

        internal GpuGroundTextureCache(long limitBytes = 128L * 1024 * 1024, long uploadLimitBytes = 8L * 1024 * 1024, int maxUploadsPerFrame = 2)
        {
            domain = GpuTextureDomain.CaptureCurrent()
                ?? throw new InvalidOperationException("Current GL context required");
            if (limitBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limitBytes));
            limit = limitBytes;
            if (uploadLimitBytes <= 0 || maxUploadsPerFrame <= 0)
                throw new ArgumentOutOfRangeException(nameof(uploadLimitBytes));
            uploadLimit = uploadLimitBytes;
            maxUploads = maxUploadsPerFrame;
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
                lru.Remove(node);
                lru.AddLast(node);
                handle = node.Value.Handle;
                Hits++;
                return true;
            }
            Misses++;
            int w = source.Width, h = source.Height;
            long bytes = (long)w * h * 4;
            if (w <= 0 || h <= 0 || w > maxSize || h > maxSize ||
                bytes > limit || bytes > uploadLimit ||
                uploads >= maxUploads || uploadBytes + bytes > uploadLimit ||
                source.PixelFormat != PixelFormat.Format32bppPArgb)
            {
                Deferrals++;
                return false;
            }
            // Charge attempts, not only successful uploads.
            uploads++;
            uploadBytes += bytes;
            // Abort this upload on a pre-existing GL error (GetError consumes it).
            if (Gl.GetError() != 0) return false;
            Gl.GetIntegerv(0x8069u, out int binding);
            foreach (var e in lru)
                if (e.Name == unchecked((uint)binding)) return false;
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
                if (data.Stride != w * 4) return false;
                while (Bytes > limit - bytes && lru.First != null)
                {
                    RemoveNode(lru.First);
                    Evictions++;
                }
                name = Gl.GenTexture();
                if (name == 0) return false;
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
                if (Gl.GetError() != 0) return false;
                var entry = new Entry { Source=new WeakReference<Bitmap>(source), Name=name, Bytes=bytes,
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
            if (entries.TryGetValue(source,out var node)) RemoveNode(node);
        }
        public void Dispose()
        {
            if (disposed) return;
            Check();
            while (lru.First != null) RemoveNode(lru.First);
            domain.Invalidate();
            disposed = true;
        }
        // Only after the owning context has actually been destroyed.
        internal void AbandonDestroyedContext()
        {
            if (disposed) return;
            if (domain.IsCurrent) throw new InvalidOperationException("Context still current");
            domain.Invalidate();
            entries = new ConditionalWeakTable<Bitmap, LinkedListNode<Entry>>();
            lru.Clear();
            Bytes = 0;
            disposed = true;
        }
    }
}
