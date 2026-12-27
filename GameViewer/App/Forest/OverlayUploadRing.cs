using System;
using System.Runtime.InteropServices;
using Core.Gfx;
using GameViewer.App.Render;
using GameViewer.Core.Logic;

namespace GameViewer.App.Forest
{
    // Owning ZoneGl context only. Two bounded unpack slots. No waits with a
    // nonzero timeout: a busy/unsupported ring uses the original CPU upload.
    internal sealed class OverlayUploadRing : IDisposable
    {
        private const uint Unpack = 0x88EC, StreamDraw = 0x88E0;
        private const int Limit = 16 * 1024 * 1024;
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr Fence(uint condition, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint Wait(IntPtr sync, uint flags, ulong timeout);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void DeleteSync(IntPtr sync);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void SubData(uint target, IntPtr offset, IntPtr size, IntPtr data);
        [DllImport("opengl32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr wglGetProcAddress(string name);
        [DllImport("opengl32.dll", EntryPoint = "glFlush")]
        private static extern void Flush();
        private sealed class Slot { internal uint Buffer; internal int Capacity; internal IntPtr Sync; }
        private readonly Slot[] slots = { new Slot(), new Slot() };
        private readonly GpuTextureDomain domain = GpuTextureDomain.CaptureCurrent()
            ?? throw new InvalidOperationException("Current GL context required");
        private Fence fence; private Wait wait; private DeleteSync delete; private SubData subData;
        private bool checkedApi, disabled;
        internal bool Disabled => disabled;
        internal long Uploads { get; private set; }
        internal long Busy { get; private set; }
        internal long Failures { get; private set; }
        internal long Allocations { get; private set; }
        private static T Proc<T>(string name) where T : Delegate
        {
            var p = wglGetProcAddress(name);
            long n = p.ToInt64();
            return n == 0 || n == 1 || n == 2 || n == 3 || n == -1 ? null :
                Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        private bool Ready()
        {
            if (disabled || !domain.IsCurrent) return false;
            if (!checkedApi)
            {
                checkedApi = true;
                fence = Proc<Fence>("glFenceSync"); wait = Proc<Wait>("glClientWaitSync");
                delete = Proc<DeleteSync>("glDeleteSync"); subData = Proc<SubData>("glBufferSubData");
                disabled = fence == null || wait == null || delete == null || subData == null;
            }
            return !disabled;
        }
        // Texture and pixel unpack parameters are established by ZoneGl.
        internal bool TryUpload(int width, int height, IntPtr pixels, bool allocate)
        {
            long bytes64 = (long)width * height * 4;
            if (bytes64 <= 0 || bytes64 > Limit || pixels == IntPtr.Zero || !Ready()) return false;
            int bytes = (int)bytes64;
            Slot best = null;
            try
            {
                foreach (var slot in slots)
                {
                    if (slot.Sync != IntPtr.Zero)
                    {
                        uint status = wait(slot.Sync, 0, 0);
                        if (status == 0x911B) continue;
                        if (status != 0x911A && status != 0x911C) throw new InvalidOperationException("Unpack fence failed");
                        delete(slot.Sync); slot.Sync = IntPtr.Zero;
                    }
                    if (RenderWorkPolicy.PreferPboSlot(slot.Capacity, best?.Capacity ?? -1, bytes)) best = slot;
                }
                if (best == null) { ++Busy; return false; }
                if (best.Buffer == 0) best.Buffer = Gl.GenBuffer();
                if (best.Buffer == 0) throw new InvalidOperationException("Unpack PBO allocation failed");
                Gl.BindBuffer(Unpack, best.Buffer);
                if (best.Capacity < bytes)
                {
                    int capacity = RenderWorkPolicy.PboCapacity(bytes, Limit);
                    Gl.BufferData(Unpack, (IntPtr)capacity, IntPtr.Zero, StreamDraw);
                    if (Gl.GetError() != 0) throw new InvalidOperationException("Unpack PBO storage failed");
                    best.Capacity = capacity; ++Allocations;
                }
                subData(Unpack, IntPtr.Zero, (IntPtr)bytes, pixels);
                if (Gl.GetError() != 0) throw new InvalidOperationException("Unpack PBO copy failed");
                if (allocate)
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, width, height, 0, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                else Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, 0, width, height, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                if (Gl.GetError() != 0) throw new InvalidOperationException("Unpack texture upload failed");
                best.Sync = fence(0x9117, 0);
                uint fenceError = Gl.GetError();
                if (best.Sync == IntPtr.Zero || fenceError != 0) throw new InvalidOperationException("Unpack fence creation failed");
                Flush(); ++Uploads;
                return true;
            }
            catch (Exception ex)
            {
                ++Failures; disabled = true;
                System.Diagnostics.Trace.WriteLine("RP48 overlay upload fallback: " + ex.Message);
                // GL deletion is deferred while commands still reference the buffer.
                // No unfenced storage is ever reused.
                ReleaseSlots();
                return false;
            }
            finally { Gl.BindBuffer(Unpack, 0); }
        }
        private void ReleaseSlots()
        {
            foreach (var slot in slots)
            {
                if (slot.Sync != IntPtr.Zero) { delete(slot.Sync); slot.Sync = IntPtr.Zero; }
                if (slot.Buffer != 0) { Gl.DeleteBuf(slot.Buffer); slot.Buffer = 0; }
                slot.Capacity = 0;
            }
        }
        public void Dispose()
        {
            if (!domain.IsCurrent) throw new InvalidOperationException("Owning GL context required");
            ReleaseSlots(); disabled = true; domain.Invalidate();
        }
    }
}
