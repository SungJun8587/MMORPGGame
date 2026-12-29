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
        private sealed class AsyncSlot
        {
            public uint Buffer; public IntPtr Fence; public Inst Owner;
            public int Cell, Capacity; public long Stamp;
            public long TimeoutFrame = long.MinValue;
            public int CapacityLimit = MaxCell * MaxCell * 4;
        }
        // Two small overflow slots address bursts of distant idle actors without
        // duplicating the large hero-sized storage (at most 512 KiB extra).
        private static readonly AsyncSlot[] AsyncSlots = {
            new AsyncSlot(), new AsyncSlot(), new AsyncSlot(), new AsyncSlot(),
            new AsyncSlot { CapacityLimit = 256 * 256 * 4 },
            new AsyncSlot { CapacityLimit = 256 * 256 * 4 }
        };
        private static Inst _asyncOwner;
        private static long _asyncStamp;
        private static bool _asyncSubmitted, _asyncChecked, _asyncAvailable;
        public static long AsyncReadbackSubmits { get; private set; }
        public static long AsyncReadbackCompletes { get; private set; }
        public static long AsyncReadbackAbandoned { get; private set; }
        public static long AsyncExpired { get; private set; }
        public static long AsyncIncompatible { get; private set; }
        public static long AsyncOwnerRemoved { get; private set; }
        public static long AsyncLateCompleted { get; private set; }
        public static long AsyncReadbackFallbacks { get; private set; }
        public static long AsyncPboReallocations { get; private set; }
        public static long AsyncPboBytes { get { long n = 0; foreach (var s in AsyncSlots) n += s.Capacity; return n; } }
        public static long AsyncPboBusy { get; private set; }
        public static long AsyncContextChecksAvoided { get; private set; }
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
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr MapRange(uint target, IntPtr offset, IntPtr length, uint access);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate byte Unmap(uint target);
        [DllImport("opengl32.dll", EntryPoint = "glFlush")] private static extern void FlushReadback();
        private static MapRange _mapRange;
        private static Unmap _unmap;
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
                // Mapping is optional: drivers without it retain GetBufferSubData.
                try { _mapRange = Proc<MapRange>("glMapBufferRange"); _unmap = Proc<Unmap>("glUnmapBuffer"); }
                catch (NotSupportedException) { _mapRange = null; _unmap = null; }
                return _asyncAvailable = true;
            } catch (Exception ex) { Log("Async readback unavailable: " + ex.Message); return false; }
        }
        private static uint PollFence(AsyncSlot s)
        {
            if (s.TimeoutFrame == _frameNow) return 0x911B;
            uint result = _wait(s.Fence, 0, 0);
            if (result == 0x911B) s.TimeoutFrame = _frameNow;
            return result;
        }
        private static void ClearSlot(AsyncSlot s) { s.TimeoutFrame = long.MinValue; if (s.Fence != IntPtr.Zero) _deleteFence(s.Fence); s.Fence = IntPtr.Zero; s.Owner = null; }
        private static void DisableAsync(Exception ex)
        {
            ++AsyncReadbackFallbacks; _asyncAvailable = false;
            Log("Async readback fallback: " + ex.Message);
            // Ensure GL deletion is never issued into a foreign context after
            // an EnsureCurrent failure; retained names are cleaned at shutdown.
            try { _ctx.EnsureCurrent(); ReleaseAsync(); }
            catch (Exception cleanup) { Log("Async readback cleanup deferred: " + cleanup.Message); }
            _asyncChecked = true;
        }
        // RQ03B: avoid rendering an idle pose when all PBO slots are occupied.
        // Active actors and expired cached poses still use the normal render path.
        private static void ReclaimExpiredAsync(long now)
        {
            if (!_asyncAvailable) return;
            try
            {
                bool current = false;
                foreach (var s in AsyncSlots)
                {
                    if (s.Fence == IntPtr.Zero) continue;
                    if (s.Owner != null && (now < s.Stamp || now - s.Stamp >= 250))
                        { s.Owner = null; ++AsyncReadbackAbandoned; ++AsyncExpired; }
                    if (s.Owner != null) continue;
                    if (s.TimeoutFrame == _frameNow) { ++AsyncContextChecksAvoided; continue; }
                    if (!current) { _ctx.EnsureCurrent(); current = true; }
                    uint r = PollFence(s);
                    if (r == 0x911A || r == 0x911C) ClearSlot(s);
                    else if (r != 0x911B) throw new InvalidOperationException("Fence wait failed");
                }
            }
            catch (Exception ex) { DisableAsync(ex); }
        }
        private static bool DeferIdleReadback(int cell)
        {
            if (!GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback) return false;
            try
            {
                // A free compatible slot needs no GL call or context switch.
                long bytes = (long)cell * cell * 4;
                if (_asyncAvailable)
                {
                    bool compatibleSlot = false, mayReclaim = false;
                    foreach (var slot in AsyncSlots)
                    {
                        if (bytes > slot.CapacityLimit) continue;
                        compatibleSlot = true;
                        if (slot.Fence == IntPtr.Zero) return false;
                        if (slot.Owner == null && slot.TimeoutFrame != _frameNow) mayReclaim = true;
                    }
                    if (!compatibleSlot) return false;
                    if (!mayReclaim) { ++AsyncContextChecksAvoided; ++AsyncPboBusy; return true; }
                }
                _ctx.EnsureCurrent();
                if (!AsyncReady()) return false;
                foreach (var s in AsyncSlots)
                {
                    if (bytes > s.CapacityLimit) continue;
                    if (s.Fence == IntPtr.Zero) return false;
                    if (s.Owner != null) continue;
                    uint r = PollFence(s);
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
                int bytes = checked(cell * cell * 4);
                AsyncSlot best = null;
                foreach (var s in AsyncSlots) {
                    if (s.Fence != IntPtr.Zero && s.Owner == null) {
                        uint r = PollFence(s); if (r != 0x911A && r != 0x911C && r != 0x911B) throw new InvalidOperationException("Fence wait failed");
                        if (r == 0x911A || r == 0x911C) ClearSlot(s);
                    }
                    if (s.Fence != IntPtr.Zero || bytes > s.CapacityLimit) continue;
                    if (GameViewer.Core.Logic.RenderWorkPolicy.PreferPboSlot(s.Capacity, best?.Capacity ?? -1, bytes)) best = s;
                }
                if (best != null) {
                    var s = best;
                    if (s.Buffer == 0) _gen(1, out s.Buffer);
                    if (s.Buffer == 0) throw new InvalidOperationException("PBO allocation failed");
                    _bind(PackBuffer, s.Buffer);
                    try {
                        if (s.Capacity < bytes) {
                            int capacity = GameViewer.Core.Logic.RenderWorkPolicy.PboCapacity(bytes, s.CapacityLimit);
                            if (capacity == 0) throw new InvalidOperationException("PBO capacity out of range");
                            _data(PackBuffer, (IntPtr)capacity, IntPtr.Zero, StreamRead);
                            if (Gl.GetError() != 0) throw new InvalidOperationException("PBO storage allocation failed");
                            s.Capacity = capacity; ++AsyncPboReallocations;
                        }
                        Gl.ReadPixels(0, 0, cell, cell, Gl.BGRA, Gl.UNSIGNED_BYTE, IntPtr.Zero);
                        s.TimeoutFrame = long.MinValue;
                        s.Fence = _fence(0x9117, 0);
                        if (s.Fence == IntPtr.Zero || Gl.GetError() != 0) throw new InvalidOperationException("PBO submit failed");
                        // Flush once at submission, never ask each zero-timeout poll to flush.
                        FlushReadback();
                        s.Owner = owner; s.Cell = cell; s.Stamp = stamp; ++AsyncReadbackSubmits; return true;
                    } finally { _bind(PackBuffer, 0); }
                }
                ++AsyncPboBusy; ++AsyncReadbackFallbacks; return false;
            } catch (Exception ex) { DisableAsync(ex); return false; }
        }
        private static bool PollAsync(Inst owner, int cell, bool compatible, long now, int maximumAgeMs)
        {
            if (!_asyncAvailable) return false;
            try {
                foreach (var s in AsyncSlots) {
                    if (s.Owner != owner) continue;
                    bool enabled = GameViewer.Core.Config.EngineConfig.Current.Graphics.EnableAsyncMonsterReadback;
                    bool mayDisplayOld = GameViewer.Core.Logic.RenderWorkPolicy.AcceptIdleReadback(
                        compatible, s.Cell == cell, now, s.Stamp, owner.Stamp, enabled, maximumAgeMs);
                    if (!GameViewer.Core.Logic.RenderWorkPolicy.AcceptCompletedIdleReadback(
                        compatible, s.Cell == cell, now, s.Stamp, owner.Stamp, enabled, maximumAgeMs))
                    {
                        s.Owner = null; ++AsyncReadbackAbandoned;
                        if (!compatible || s.Cell != cell || !enabled) ++AsyncIncompatible; else ++AsyncExpired;
                        return false;
                    }
                    // Same-frame timeout is already known; avoid a WGL context switch too.
                    if (s.TimeoutFrame == _frameNow)
                    {
                        ++AsyncContextChecksAvoided;
                        if (mayDisplayOld) return true;
                        s.Owner = null; ++AsyncReadbackAbandoned; ++AsyncExpired; return false;
                    }
                    _ctx.EnsureCurrent();
                    uint r = PollFence(s);
                    if (r == 0x911B)
                    {
                        if (mayDisplayOld) return true;
                        s.Owner = null; ++AsyncReadbackAbandoned; ++AsyncExpired; return false;
                    }
                    if (r != 0x911A && r != 0x911C) throw new InvalidOperationException("Fence wait failed");
                    long copyStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    _bind(PackBuffer, s.Buffer);
                    try
                    {
                        int bytes = checked(cell * cell * 4);
                        IntPtr mapped = _mapRange == null ? IntPtr.Zero : _mapRange(PackBuffer, IntPtr.Zero, (IntPtr)bytes, 1);
                        if (mapped != IntPtr.Zero)
                        {
                            // A corrupt/unmapped buffer must never be considered a fresh cached pose.
                            try { CopyReadbackRows(mapped, owner.Bmp, cell); }
                            finally
                            {
                                if (_unmap(PackBuffer) == 0) throw new InvalidOperationException("PBO unmap failed");
                            }
                        }
                        else
                        {
                            if (_mapRange != null) { Gl.GetError(); _mapRange = null; _unmap = null; }
                            _getData(PackBuffer, IntPtr.Zero, (IntPtr)bytes, Marshal.UnsafeAddrOfPinnedArrayElement(_px, 0));
                            if (Gl.GetError() != 0) throw new InvalidOperationException("PBO copy failed");
                            CopyReadbackRows(Marshal.UnsafeAddrOfPinnedArrayElement(_px, 0), owner.Bmp, cell);
                        }
                    }
                    catch { owner.Stamp = now - 10000; owner.SynchronousPose = false; throw; }
                    finally { _bind(PackBuffer, 0); }
                    AsyncCopyMilliseconds += (System.Diagnostics.Stopwatch.GetTimestamp() - copyStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    owner.Stamp = s.Stamp;
                    // The last sampled animation output belongs to this completed bitmap;
                    // no newer sample can have been submitted while the owner was pending.
                    owner.SynchronousPose = true;
                    if (!mayDisplayOld) ++AsyncLateCompleted;
                    ClearSlot(s); ++AsyncReadbackCompletes; return true;
                }
            } catch (Exception ex) { DisableAsync(ex); }
            return false;
        }
        // Both immediate hero/pet/monster readbacks and completed idle PBOs use the
        // same full-resolution copy. Negative bitmap stride is honored.
        private static unsafe void CopyReadbackRows(IntPtr source, Bitmap dst, int cell)
        {
            var bd = dst.LockBits(new Rectangle(0, 0, cell, cell), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int row = checked(cell * 4);
                if (Math.Abs((long)bd.Stride) < row) throw new InvalidOperationException("Invalid actor bitmap stride");
                // Validate the full offset once, then walk the same full-resolution
                // rows in reverse order without a checked offset calculation per row.
                byte* src = (byte*)source + GameViewer.Core.Logic.RenderWorkPolicy.ReadbackRowOffset(cell, 0);
                byte* target = (byte*)bd.Scan0;
                for (int y = 0; y < cell; ++y)
                {
                    Buffer.MemoryCopy(src, target, row, row);
                    if (y + 1 < cell) { src -= row; target += bd.Stride; }
                }
            }
            finally { dst.UnlockBits(bd); GameViewer.App.Render.GfxImages.Touch(dst); }
        }
        private static void ForgetAsync(Inst owner) { foreach (var s in AsyncSlots) if (s.Owner == owner) { s.Owner = null; ++AsyncReadbackAbandoned; ++AsyncOwnerRemoved; } }
        private static void ReleaseAsync()
        {
            foreach (var s in AsyncSlots) { ClearSlot(s); if (s.Buffer != 0) { _delete(1, ref s.Buffer); s.Buffer = 0; } s.Capacity = 0; }
            _asyncAvailable = false; _asyncChecked = false; _mapRange = null; _unmap = null;
        }
    }
}
