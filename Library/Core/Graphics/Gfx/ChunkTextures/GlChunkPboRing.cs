using System;
using System.Runtime.InteropServices;

namespace Core.Gfx.ChunkTextures
{
    // Owned by one GL device; caller verifies current context and unpack state.
    internal sealed class GlChunkPboRing : IDisposable
    {
        const uint Target = 0x88EC, StreamDraw = 0x88E0;
        [DllImport("opengl32.dll")] static extern IntPtr wglGetProcAddress(string name);
        [DllImport("opengl32.dll", EntryPoint = "glFlush")] static extern void Flush();
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr Fence(uint condition, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate uint Wait(IntPtr sync, uint flags, ulong timeout);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void DeleteSync(IntPtr sync);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void SubData(uint target, IntPtr offset, IntPtr size, IntPtr data);
        static T Load<T>(string name) where T : Delegate
        {
            var p = wglGetProcAddress(name);
            long v = p.ToInt64();
            return v == 0 || v == 1 || v == 2 || v == 3 || v == -1 ? null : Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        sealed class Slot { public uint Id; public IntPtr Sync; public bool Poisoned; }
        readonly Slot[] _slots;
        readonly int _bytes;
        readonly Fence _fence;
        readonly Wait _wait;
        readonly DeleteSync _delete;
        readonly SubData _sub;
        int _next;
        bool _disposed;
        GlChunkPboRing(int count, int bytes, Fence fence, Wait wait, DeleteSync delete, SubData sub)
        {
            _slots = new Slot[count];
            for (int i = 0; i < count; i++) _slots[i] = new Slot();
            _bytes = bytes; _fence = fence; _wait = wait; _delete = delete; _sub = sub;
        }
        internal static GlChunkPboRing TryCreate(int count, int bytes)
        {
            if (count < 1 || count > 8 || bytes < 1 || (long)count * bytes > 64L * 1024 * 1024)
                throw new ArgumentOutOfRangeException("PBO budget");
            var f = Load<Fence>("glFenceSync"); var w = Load<Wait>("glClientWaitSync");
            var d = Load<DeleteSync>("glDeleteSync"); var s = Load<SubData>("glBufferSubData");
            return f == null || w == null || d == null || s == null || Gl.BindBuffer == null
                ? null : new GlChunkPboRing(count, bytes, f, w, d, s);
        }
        static void Check()
        {
            uint error = Gl.GetError();
            if (error != 0) throw new InvalidOperationException($"PBO GL error 0x{error:X}");
        }
        internal bool TryUpload(IntPtr data, int length, int y, int width, int rows)
        {
            if (_disposed || data == IntPtr.Zero || length <= 0 || length > _bytes ||
                y < 0 || width <= 0 || rows <= 0 || (long)width * rows * 4 != length) return false;
            for (int i = 0; i < _slots.Length; i++)
            {
                int index = (_next + i) % _slots.Length;
                var slot = _slots[index];
                if (slot.Poisoned) continue;
                if (slot.Sync != IntPtr.Zero)
                {
                    uint status = _wait(slot.Sync, 0, 0); // producer flushed once; zero-timeout poll
                    if (status == 0x911B) continue; // timeout
                    if (status != 0x911A && status != 0x911C) { slot.Poisoned = true; Check(); continue; }
                    _delete(slot.Sync); slot.Sync = IntPtr.Zero; Check();
                }
                try
                {
                    if (slot.Id == 0)
                    {
                        slot.Id = Gl.GenBuffer(); Check();
                        if (slot.Id == 0) throw new InvalidOperationException("PBO allocation failed.");
                        Gl.BindBuffer(Target, slot.Id);
                        Gl.BufferData(Target, (IntPtr)_bytes, IntPtr.Zero, StreamDraw); Check();
                    }
                    else Gl.BindBuffer(Target, slot.Id);
                    _sub(Target, IntPtr.Zero, (IntPtr)length, data); Check();
                    Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, y, width, rows, Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                    Check();
                    slot.Sync = _fence(0x9117, 0); Check();
                    if (slot.Sync == IntPtr.Zero) throw new InvalidOperationException("PBO fence failed.");
                    Flush(); // submit fence once; no repeated flush on polling
                    _next = (index + 1) % _slots.Length;
                    return true;
                }
                catch (InvalidOperationException ex)
                {
                    // Never reuse an unfenced slot. The caller can issue the
                    // same full row upload from CPU memory after unbinding.
                    slot.Poisoned = true;
                    System.Diagnostics.Trace.WriteLine("Chunk PBO fallback: " + ex.Message);
                    return false;
                }
                finally { Gl.BindBuffer(Target, 0); }
            }
            return false;
        }
        public void Dispose()
        {
            if (_disposed) return;
            Check();
            foreach (var slot in _slots)
            {
                if (slot.Sync != IntPtr.Zero) { _delete(slot.Sync); Check(); slot.Sync = IntPtr.Zero; }
                if (slot.Id != 0) { Gl.DeleteBuf(slot.Id); Check(); slot.Id = 0; }
            }
            _disposed = true;
        }
    }
}
