using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Core.Gfx;
namespace GameViewer.App.Forest
{
    internal static partial class MonsterGl
    {
        private const uint PackBuffer = 0x88EB, StreamRead = 0x88E1;
        private sealed class AsyncSlot { public uint Buffer; public IntPtr Fence; public Inst Owner; public int Cell; public int Capacity; public long Stamp; }
        private static readonly AsyncSlot[] AsyncSlots = { new AsyncSlot(), new AsyncSlot(), new AsyncSlot() };
        private static Inst _asyncOwner;
        private static long _asyncStamp;
        private static bool _asyncSubmitted, _asyncChecked, _asyncAvailable;
        public static long AsyncReadbackSubmits { get; private set; }
        public static long AsyncReadbackCompletes { get; private set; }
        public static long AsyncReadbackFallbacks { get; private set; }
        public static long AsyncPboReallocations { get; private set; }
        public static long AsyncPboBytes { get { long n = 0; foreach (var s in AsyncSlots) n += s.Capacity; return n; } }
        public static long AsyncPboBusy { get; private set; }
        public static double AsyncCopyMilliseconds { get; private set; }
        [DllImport("opengl32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr wglGetProcAddress(string name);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Gen(int n, out uint b);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Delete(int n, ref uint b);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Bind(uint target, uint b);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void Data(uint target, IntPtr size, IntPtr data, uint usage);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr Fence(uint condition, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint Wait(IntPtr sync, uint flags, ulong timeout);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void DeleteFence(IntPtr sync);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void GetData(uint target, IntPtr offset, IntPtr size, IntPtr dst);
        private static Gen _gen; private static Delete _delete; private static Bind _bind; private static Data _data;
        private static Fence _fence; private static Wait _wait; private static DeleteFence _deleteFence; private static GetData _getData;
        private static T Proc<T>(string name) where T : Delegate
        {
            IntPtr p = wglGetProcAddress(name); long v = p.ToInt64();
            if (v == 0 || v == 1 || v == 2 || v == 3 || v == -1) throw new NotSupportedException(name);
            return Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        private static bool AsyncReady()
        {
            if (!GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback) return false;
            if (_asyncChecked) return _asyncAvailable;
            _asyncChecked = true;
            try {
                _gen = Proc<Gen>("glGenBuffers"); _delete = Proc<Delete>("glDeleteBuffers"); _bind = Proc<Bind>("glBindBuffer");
                _data = Proc<Data>("glBufferData"); _fence = Proc<Fence>("glFenceSync"); _wait = Proc<Wait>("glClientWaitSync");
                _deleteFence = Proc<DeleteFence>("glDeleteSync"); _getData = Proc<GetData>("glGetBufferSubData");
                return _asyncAvailable = true;
            } catch (Exception ex) { Log("Async readback unavailable: " + ex.Message); return false; }
        }
        private static void ClearSlot(AsyncSlot s) { if (s.Fence != IntPtr.Zero) _deleteFence(s.Fence); s.Fence = IntPtr.Zero; s.Owner = null; }
        private static void DisableAsync(Exception ex) { ++AsyncReadbackFallbacks; _asyncAvailable = false; Log("Async readback fallback: " + ex.Message); ReleaseAsync(); _asyncChecked = true; }
        // RQ03B: avoid rendering an idle pose when all PBO slots are occupied.
        // Active actors and expired cached poses still use the normal render path.
        private static bool DeferIdleReadback()
        {
            if (!GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback) return false;
            try
            {
                _ctx.EnsureCurrent();
                if (!AsyncReady()) return false;
                foreach (var s in AsyncSlots)
                {
                    if (s.Fence == IntPtr.Zero) return false;
                    if (s.Owner != null) continue;
                    uint r = _wait(s.Fence, 1, 0);
                    if (r == 0x911A || r == 0x911C)
                    {
                        ClearSlot(s);
                        return false;
                    }
                    if (r != 0x911B) throw new InvalidOperationException("Fence wait failed");
                }
                ++AsyncPboBusy;
                return true;
            }
            catch (Exception ex) { DisableAsync(ex); return false; }
        }
        private static bool SubmitAsync(Inst owner, int cell, long stamp)
        {
            if (!AsyncReady()) return false;
            try {
                foreach (var s in AsyncSlots) {
                    if (s.Fence != IntPtr.Zero && s.Owner == null) {
                        uint r = _wait(s.Fence, 1, 0); if (r == 0x911D) throw new InvalidOperationException("Fence wait failed");
                        if (r == 0x911A || r == 0x911C) ClearSlot(s);
                    }
                    if (s.Fence != IntPtr.Zero) continue;
                    if (s.Buffer == 0) _gen(1, out s.Buffer);
                    if (s.Buffer == 0) throw new InvalidOperationException("PBO allocation failed");
                    _bind(PackBuffer, s.Buffer);
                    try {
                        int bytes = checked(cell * cell * 4);
                        if (s.Capacity < bytes) {
                            _data(PackBuffer, (IntPtr)bytes, IntPtr.Zero, StreamRead);
                            if (Gl.GetError() != 0) throw new InvalidOperationException("PBO storage allocation failed");
                            s.Capacity = bytes; ++AsyncPboReallocations;
                        }
                        Gl.ReadPixels(0, 0, cell, cell, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                        s.Fence = _fence(0x9117, 0);
                        if (s.Fence == IntPtr.Zero || Gl.GetError() != 0) throw new InvalidOperationException("PBO submit failed");
                        s.Owner = owner; s.Cell = cell; s.Stamp = stamp; ++AsyncReadbackSubmits; return true;
                    } finally { _bind(PackBuffer, 0); }
                }
                ++AsyncPboBusy; ++AsyncReadbackFallbacks; return false;
            } catch (Exception ex) { DisableAsync(ex); return false; }
        }
        private static bool PollAsync(Inst owner, int cell, bool compatible, long now)
        {
            if (!_asyncAvailable) return false;
            try {
                foreach (var s in AsyncSlots) {
                    if (s.Owner != owner) continue;
                    if (!compatible || s.Cell != cell || now < s.Stamp || now - owner.Stamp >= 250 || !GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback) { s.Owner = null; return false; }
                    _ctx.EnsureCurrent();
                    uint r = _wait(s.Fence, 1, 0);
                    if (r == 0x911B) return true;
                    if (r != 0x911A && r != 0x911C) throw new InvalidOperationException("Fence wait failed");
                    long copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    _bind(PackBuffer, s.Buffer);
                    try { _getData(PackBuffer, IntPtr.Zero, (IntPtr)(cell * cell * 4), Marshal.UnsafeAddrOfPinnedArrayElement(_px, 0)); if (Gl.GetError() != 0) throw new InvalidOperationException("PBO copy failed"); }
                    finally { _bind(PackBuffer, 0); }
                    var dst = owner.Bmp;
                    var bd = dst.LockBits(new Rectangle(0, 0, cell, cell), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try { int row = cell * 4; for (int y = 0; y < cell; ++y) Marshal.Copy(_px, (cell - 1 - y) * row, IntPtr.Add(bd.Scan0, y * bd.Stride), row); }
                    finally { dst.UnlockBits(bd); GameViewer.App.Render.GfxImages.Touch(dst); }
                    AsyncCopyMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - copyStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    owner.Stamp = s.Stamp; ClearSlot(s); ++AsyncReadbackCompletes; return true;
                }
            } catch (Exception ex) { DisableAsync(ex); }
            return false;
        }
        private static void ForgetAsync(Inst owner) { foreach (var s in AsyncSlots) if (s.Owner == owner) s.Owner = null; }
        private static void ReleaseAsync()
        {
            foreach (var s in AsyncSlots) { ClearSlot(s); if (s.Buffer != 0) { _delete(1, ref s.Buffer); s.Buffer = 0; } s.Capacity = 0; }
            _asyncAvailable = false; _asyncChecked = false;
        }
    }
}
