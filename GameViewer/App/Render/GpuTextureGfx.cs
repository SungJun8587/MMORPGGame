using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace GameViewer.App.Render
{
    // Conservative context identity: distinct contexts are NOT assumed to share objects.
    internal sealed class GpuTextureDomain
    {
        [DllImport("opengl32.dll", ExactSpelling = true)]
        private static extern IntPtr wglGetCurrentContext();
        private readonly IntPtr _context;
        private readonly int _thread;
        private int _alive = 1;
        private GpuTextureDomain(IntPtr context)
        { _context = context; _thread = Environment.CurrentManagedThreadId; }
        internal static GpuTextureDomain CaptureCurrent()
        {
            IntPtr context = wglGetCurrentContext();
            return context == IntPtr.Zero ? null : new GpuTextureDomain(context);
        }
        internal bool IsCurrent => Volatile.Read(ref _alive) != 0
            && _thread == Environment.CurrentManagedThreadId
            && wglGetCurrentContext() == _context;
        internal void Invalidate() => Interlocked.Exchange(ref _alive, 0);
    }

    // Borrowed texture, never deletes GL objects. Producer invalidates before deletion/reuse.
    internal sealed class GpuTextureHandle
    {
        private readonly GpuTextureDomain _domain;
        private readonly uint _name;
        private int _alive = 1;
        internal int Width { get; }
        internal int Height { get; }
        internal bool PremultipliedAlpha { get; }
        internal bool BottomLeftOrigin { get; }
        internal GpuTextureHandle(GpuTextureDomain domain, uint name, int width, int height,
            bool premultipliedAlpha, bool bottomLeftOrigin)
        {
            if (domain == null || !domain.IsCurrent) throw new InvalidOperationException("Producer context not current");
            if (name == 0 || width <= 0 || height <= 0) throw new ArgumentException("Invalid texture");
            _domain = domain; _name = name; Width = width; Height = height;
            PremultipliedAlpha = premultipliedAlpha; BottomLeftOrigin = bottomLeftOrigin;
        }
        internal bool TryGetCurrentName(out uint name)
        {
            name = 0;
            if (Volatile.Read(ref _alive) == 0 || !_domain.IsCurrent) return false;
            name = _name; return true;
        }
        internal void Invalidate() => Interlocked.Exchange(ref _alive, 0);
    }

    // Optional extension; existing IGfx implementations remain unchanged.
    // Implementations must return false without drawing if unsupported. Consume synchronously;
    // no retaining a borrowed handle beyond the call. Respect clip, order and alpha convention.
    internal interface IGpuTextureGfx
    {
        bool TryDrawGpuTexture(GpuTextureHandle texture, RectangleF destination);
    }

    internal static class GpuTextureGfxExtensions
    {
        internal static bool TryDrawGpuTexture(this IGfx gfx, GpuTextureHandle texture, RectangleF destination)
        {
            if (!(gfx is IGpuTextureGfx gpu) || texture == null || !texture.TryGetCurrentName(out _)) return false;
            if (!(destination.Width > 0 && destination.Height > 0) ||
                !float.IsFinite(destination.X) || !float.IsFinite(destination.Y) ||
                !float.IsFinite(destination.Width) || !float.IsFinite(destination.Height)) return false;
            return gpu.TryDrawGpuTexture(texture, destination);
        }
    }
}
