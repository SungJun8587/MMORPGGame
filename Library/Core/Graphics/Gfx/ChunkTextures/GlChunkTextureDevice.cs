using System;
using System.Runtime.InteropServices;

namespace Core.Gfx.ChunkTextures
{
    public sealed class GlChunkTextureDevice : IChunkTextureRowDevice, IDisposable
    {
        [DllImport("opengl32.dll")]
        private static extern IntPtr wglGetCurrentContext();
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private readonly IntPtr _context;
        private readonly GlChunkPboRing _ring;
        public GlChunkTextureDevice() : this(0, 0) { }
        public GlChunkTextureDevice(int pboSlots, int pboSlotBytes)
        {
            _context = wglGetCurrentContext();
            if (_context == IntPtr.Zero) throw new InvalidOperationException("No current GL context.");
            if (pboSlots != 0) _ring = GlChunkPboRing.TryCreate(pboSlots, pboSlotBytes);
        }
        public void Dispose() { VerifyAccess(); _ring?.Dispose();
        }
        public void VerifyAccess()
        {
            if (Environment.CurrentManagedThreadId != _thread || wglGetCurrentContext() != _context)
                throw new InvalidOperationException("Wrong GL thread or context.");
        }
        private static void Check()
        {
            uint error = Gl.GetError();
            if (error != 0) throw new InvalidOperationException($"OpenGL error 0x{error:X}.");
        }
        private static void WithBinding(uint texture, Action action)
        {
            Gl.GetIntegerv(0x8069, out int previous); // TEXTURE_BINDING_2D
            Gl.GetIntegerv(0x88EF, out int pbo); // PIXEL_UNPACK_BUFFER_BINDING
            if (pbo != 0) throw new InvalidOperationException("Unbind pixel unpack buffer first.");
            uint[] names = { 0x0CF5, 0x0CF2, 0x0CF3, 0x0CF4 }; // alignment, row length, skip rows, skip pixels
            int[] values = new int[names.Length];
            for (int i = 0; i < names.Length; i++) Gl.GetIntegerv(names[i], out values[i]);
            Check();
            try
            {
                Gl.BindTexture(Gl.TEXTURE_2D, texture);
                for (int i = 0; i < names.Length; i++) Gl.PixelStorei(names[i], i == 0 ? 1 : 0);
                action();
                Check();
            }
            finally
            {
                for (int i = 0; i < names.Length; i++) Gl.PixelStorei(names[i], values[i]);
                Gl.BindTexture(Gl.TEXTURE_2D, unchecked((uint)previous));
            }
        }
        public uint Create(int width, int height)
        {
            VerifyAccess();
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException();
            Check();
            Gl.GetIntegerv(0x0D33, out int max);
            if (width > max || height > max) throw new ArgumentOutOfRangeException("Texture dimensions");
            uint id = Gl.GenTexture();
            if (id == 0) throw new InvalidOperationException("Texture allocation failed.");
            try
            {
                WithBinding(id, () =>
                {
                    Gl.TexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA8, width, height, 0, Gl.RGBA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                    Gl.TexParameteri(Gl.TEXTURE_2D, 0x2801, 0x2601);
                    Gl.TexParameteri(Gl.TEXTURE_2D, 0x2800, 0x2601);
                    Gl.TexParameteri(Gl.TEXTURE_2D, 0x2802, 0x812F);
                    Gl.TexParameteri(Gl.TEXTURE_2D, 0x2803, 0x812F);
                });
                return id;
            }
            catch { Gl.DeleteTex(id); throw; }
        }
        public void Upload(uint texture, int width, int height, ReadOnlyMemory<byte> rgba)
        {
            UploadRows(texture, width, height, 0, height, rgba);
        }
        public void UploadRows(uint texture, int width, int height, int y, int rows, ReadOnlyMemory<byte> rgba)
        {
            VerifyAccess();
            if (y < 0 || rows <= 0 || y > height - rows) throw new ArgumentOutOfRangeException();
            if (texture == 0 || width <= 0 || height <= 0 || rgba.Length != checked(width * rows * 4))
                throw new ArgumentException("Invalid RGBA8 upload.");
            // Pin array-backed memory without unsafe project settings.
            if (!MemoryMarshal.TryGetArray(rgba, out ArraySegment<byte> segment))
                throw new ArgumentException("Array-backed memory required.");
            var pin = GCHandle.Alloc(segment.Array, GCHandleType.Pinned);
            try
            {
                IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), segment.Offset);
                WithBinding(texture, () => {
                    if (_ring != null && _ring.TryUpload(ptr, rgba.Length, y, width, rows)) return;
                    Gl.TexSubImage2D(Gl.TEXTURE_2D, 0, 0, y, width, rows, Gl.RGBA, Gl.UNSIGNED_BYTE, ptr);
                });
            }
            finally { pin.Free(); }
        }
        public void Delete(uint texture) { VerifyAccess(); Check(); Gl.DeleteTex(texture); Check(); }
    }
}
