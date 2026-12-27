//***************************************************************************
// GlContext.cs : 화면에 보이지 않는 창에 OpenGL 컨텍스트(WGL)를 만든다.
//   장면은 전부 FBO 에 그리고 glReadPixels 로 가져가 GDI+ 로 합성하므로 창 자체는 쓰이지 않는다.
//   3.3 core 컨텍스트를 우선 시도하고, 안 되면 기본 컨텍스트가 3.3 이상인지 확인한다.
//***************************************************************************
using System;
using System.Runtime.InteropServices;

namespace Core.Gfx
{
    public sealed class GlContext : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PIXELFORMATDESCRIPTOR
        {
            public ushort nSize, nVersion; public uint dwFlags; public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift, cBlueBits, cBlueShift, cAlphaBits, cAlphaShift;
            public byte cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits, cDepthBits, cStencilBits, cAuxBuffers, iLayerType, bReserved;
            public uint dwLayerMask, dwVisibleMask, dwDamageMask;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi, EntryPoint = "CreateWindowExA")] private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern bool SwapBuffers(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PIXELFORMATDESCRIPTOR pfd);
        [DllImport("gdi32.dll")] private static extern int GetPixelFormat(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int format, ref PIXELFORMATDESCRIPTOR pfd);
        [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern bool wglDeleteContext(IntPtr rc);
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentContext();
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetCurrentDC();
        public bool DisplayCurrent => _frameDc != IntPtr.Zero && wglGetCurrentContext() == _rc && wglGetCurrentDC() == _frameDc;
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetProcAddress(string name);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr CreateContextAttribsD(IntPtr dc, IntPtr share, int[] attribs);

        private IntPtr _hwnd, _dc, _rc, _displayHwnd;
        private int _pixelFormat;
        private int _ownerThread;
        private object _shareGroup;
        public long ContextGeneration { get; private set; }
        // Identity is based on successful WGL creation, never just a requested flag.
        public bool SharesObjectsWith(GlContext other) =>
            other != null && IsCreated && other.IsCreated && _shareGroup != null &&
            ReferenceEquals(_shareGroup, other._shareGroup);
        public bool IsCreated => _rc != IntPtr.Zero && _functionsLoaded;
        private bool _functionsLoaded;
        public bool IsCurrent => IsCreated && _ownerThread == Environment.CurrentManagedThreadId && wglGetCurrentContext() == _rc;

        public bool SupportsProcedure(string name)
        {
            if (!IsCurrent || string.IsNullOrEmpty(name)) return false;
            long pointer = wglGetProcAddress(name).ToInt64();
            return pointer != 0 && pointer != -1 && pointer != 1 && pointer != 2 && pointer != 3;
        }

        /// <summary>컨텍스트를 만들고 현재 스레드에 연결한다. 실패하면 예외(메시지에 원인).</summary>
        public void Create() => Create(null);

        /// <summary>Creates a context sharing GL objects with an existing context on this thread.
        /// Fails explicitly if sharing is unavailable; never silently creates an isolated context.</summary>
        public void Create(GlContext shareWith)
        {
            if (_hwnd != IntPtr.Zero || _rc != IntPtr.Zero) throw new InvalidOperationException("Context already created.");
            int thread = Environment.CurrentManagedThreadId;
            if (shareWith != null && (!shareWith.IsCreated || shareWith._ownerThread != thread))
                throw new InvalidOperationException("Share source must be alive on the creating thread.");
            IntPtr previousRc = wglGetCurrentContext(), previousDc = wglGetCurrentDC();
            _ownerThread = thread;
            try { CreateCore(shareWith); _shareGroup = shareWith?._shareGroup ?? new object(); ++ContextGeneration; }
            catch
            {
                Dispose();
                if (previousRc != IntPtr.Zero && !wglMakeCurrent(previousDc, previousRc))
                    throw new InvalidOperationException("Context creation failed and previous context could not be restored.");
                throw;
            }
        }

        private void CreateCore(GlContext shareWith)
        {
            _hwnd = CreateWindowEx(0, "STATIC", "ForestGL", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("GL 용 창을 만들지 못했습니다.");
            _dc = GetDC(_hwnd);
            if (_dc == IntPtr.Zero) throw new InvalidOperationException("GL 용 DC 를 얻지 못했습니다.");
            PIXELFORMATDESCRIPTOR pfd = MakePfd();
            int fmt = ChoosePixelFormat(_dc, ref pfd);
            if (fmt == 0 || !SetPixelFormat(_dc, fmt, ref pfd)) throw new InvalidOperationException("픽셀 포맷을 고르지 못했습니다.");
            _pixelFormat = fmt;
            if (shareWith != null && fmt != shareWith._pixelFormat) throw new InvalidOperationException("Incompatible shared pixel format.");

            IntPtr legacy = wglCreateContext(_dc);
            if (legacy == IntPtr.Zero) throw new InvalidOperationException("OpenGL 컨텍스트를 만들지 못했습니다(그래픽 드라이버 확인).");
            if (!wglMakeCurrent(_dc, legacy)) { wglDeleteContext(legacy); throw new InvalidOperationException("OpenGL 컨텍스트를 연결하지 못했습니다."); }

            _rc = legacy;
            IntPtr p = wglGetProcAddress("wglCreateContextAttribsARB");
            if (p != IntPtr.Zero && p.ToInt64() > 3)
            {
                try
                {
                    CreateContextAttribsD d = (CreateContextAttribsD)Marshal.GetDelegateForFunctionPointer(p, typeof(CreateContextAttribsD));
                    // WGL_CONTEXT_MAJOR/MINOR_VERSION_ARB = 3.3, WGL_CONTEXT_PROFILE_MASK_ARB = CORE
                    int[] attr = { 0x2091, 3, 0x2092, 3, 0x9126, 0x00000001, 0 };
                    IntPtr core = d(_dc, shareWith == null ? IntPtr.Zero : shareWith._rc, attr);
                    if (core != IntPtr.Zero)
                    {
                        if (wglMakeCurrent(_dc, core)) { wglDeleteContext(legacy); _rc = core; }
                        else wglDeleteContext(core);
                    }
                }
                catch (Exception) { /* 기본 컨텍스트로 계속 */ }
            }
            if (shareWith != null && _rc == legacy) throw new InvalidOperationException("Shared OpenGL 3.3 context unavailable.");
            // Activation is independent of initialization; never return from CreateCore
            // merely because the native context is already current (HF2 regression).
            ActivateContext();
            string ver = Gl.GetString(Gl.VERSION);
            int major = 0, minor = 0;
            string[] parts = ver.Split(new[] { '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) { int.TryParse(parts[0], out major); int.TryParse(parts[1], out minor); }
            if (major < 3 || (major == 3 && minor < 3)) throw new InvalidOperationException("OpenGL 3.3 이상이 필요합니다(현재 " + ver + ").");
            Gl.Load();
            _functionsLoaded = true;
        }

        private static PIXELFORMATDESCRIPTOR MakePfd()
        {
            PIXELFORMATDESCRIPTOR pfd = new PIXELFORMATDESCRIPTOR();
            pfd.nSize = (ushort)Marshal.SizeOf(typeof(PIXELFORMATDESCRIPTOR)); pfd.nVersion = 1;
            pfd.dwFlags = 0x04 | 0x20 | 0x01;      // PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER
            pfd.iPixelType = 0; pfd.cColorBits = 32; pfd.cAlphaBits = 8; pfd.cDepthBits = 24; pfd.iLayerType = 0;
            return pfd;
        }

        /// <summary>
        /// 이 컨텍스트로 실제 창(hwnd)에 그리도록 연결한다: 같은 픽셀 포맷을 그 창에 지정하고 컨텍스트를 그 창에 붙여 본다.
        /// 한 번 포맷이 지정된 창은 GDI 로 그릴 수 없게 될 수 있으므로, 모든 GL 자원을 만들고 검사한 뒤 마지막에 부른다. 실패하면 false(창은 그대로).
        /// </summary>
        public bool AttachDisplay(IntPtr hwnd)
        {
            IntPtr dc = GetDC(hwnd);
            if (dc == IntPtr.Zero) return false;
            try
            {
                PIXELFORMATDESCRIPTOR pfd = MakePfd();
                int fmt = ChoosePixelFormat(dc, ref pfd);
                if (fmt == 0 || fmt != _pixelFormat) return false;           // 숨은 창과 같은 포맷이어야 같은 컨텍스트를 쓸 수 있다
                int existing = GetPixelFormat(dc);
                if (existing != 0 ? existing != fmt : !SetPixelFormat(dc, fmt, ref pfd)) return false;
                if (!wglMakeCurrent(dc, _rc)) return false;        // 붙여 본다(되는지 확인). DC 는 곧 놓으므로 바로 떼어 둔다
                wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
                _displayHwnd = hwnd;
                return true;
            }
            finally { ReleaseDC(hwnd, dc); }
        }

        /// <summary>그리기를 시작한다: 연결한 창의 DC 를 얻어 컨텍스트를 거기에 붙인다. 끝나면 EndDisplay.</summary>
        private IntPtr _frameDc;
        public bool BeginDisplay()
        {
            if (_displayHwnd == IntPtr.Zero || _frameDc != IntPtr.Zero) return false;
            _frameDc = GetDC(_displayHwnd);
            if (_frameDc == IntPtr.Zero) return false;
            if (!wglMakeCurrent(_frameDc, _rc)) { ReleaseDC(_displayHwnd, _frameDc); _frameDc = IntPtr.Zero; return false; }
            return true;
        }

        /// <summary>그린 것을 화면에 올린다(더블 버퍼 교환).</summary>
        public void EndDisplay()
        {
            if (_frameDc == IntPtr.Zero) return;
            try
            {
                if (!SwapBuffers(_frameDc))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SwapBuffers failed");
            }
            finally { if (wglGetCurrentContext() == _rc) wglMakeCurrent(IntPtr.Zero, IntPtr.Zero); ReleaseDC(_displayHwnd, _frameDc); _frameDc = IntPtr.Zero; }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate bool SwapIntervalD(int interval);
        /// <summary>수직 동기화(1)/끔(0). 확장이 없으면 무시.</summary>
        public void SetSwapInterval(int interval)
        {
            try
            {
                IntPtr p = wglGetProcAddress("wglSwapIntervalEXT");
                if (p != IntPtr.Zero && p.ToInt64() > 3) ((SwapIntervalD)Marshal.GetDelegateForFunctionPointer(p, typeof(SwapIntervalD)))(interval);
            }
            catch (Exception) { }
        }

        public bool HasDisplay { get { return _displayHwnd != IntPtr.Zero; } }

        public string Description { get { return Gl.GetString(Gl.RENDERER) + " / OpenGL " + Gl.GetString(Gl.VERSION); } }

        /// <summary>이 스레드에 컨텍스트가 연결돼 있는지 확인하고 아니면 다시 연결한다.</summary>
        private static long _switches, _noopActivations;
        public static long Switches => System.Threading.Interlocked.Read(ref _switches);
        public static long NoopActivations => System.Threading.Interlocked.Read(ref _noopActivations);
        public void EnsureCurrent()
        {
            if (!IsCreated || _ownerThread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Live OpenGL context on owner thread required.");
            ActivateContext();
        }

        private void ActivateContext()
        {
            // Preserve the display DC if this same context already owns it.
            if (wglGetCurrentContext() == _rc)
            {
                System.Threading.Interlocked.Increment(ref _noopActivations);
                return;
            }
            if (!wglMakeCurrent(_dc, _rc))
                throw new InvalidOperationException("Cannot activate OpenGL context.");
            System.Threading.Interlocked.Increment(ref _switches);
        }

        public void Dispose()
        {
            if (_ownerThread != 0 && _ownerThread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Dispose must run on the creating thread.");
            if (_rc != IntPtr.Zero)
            {
                if (wglGetCurrentContext() == _rc && !wglMakeCurrent(IntPtr.Zero, IntPtr.Zero))
                    throw new InvalidOperationException("Cannot detach OpenGL context.");
                if (!wglDeleteContext(_rc)) throw new InvalidOperationException("Cannot delete OpenGL context.");
                _rc = IntPtr.Zero;
                _functionsLoaded = false;
            }
            if (_frameDc != IntPtr.Zero) { ReleaseDC(_displayHwnd, _frameDc); _frameDc = IntPtr.Zero; }
            if (_dc != IntPtr.Zero) { ReleaseDC(_hwnd, _dc); _dc = IntPtr.Zero; }
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            _displayHwnd = IntPtr.Zero;
            _ownerThread = 0; _shareGroup = null;
        }
    }
}
