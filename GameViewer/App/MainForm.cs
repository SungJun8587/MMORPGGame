//***************************************************************************
// MainForm.cs : 뷰어 창. 타이머로 GameCanvas.Tick() 을 돌린다.
//***************************************************************************
using System;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using GameViewer.Core;

namespace GameViewer.App
{
    public sealed class MainForm : Form
    {
        private readonly GameCanvas _canvas;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        // UC08CD25: wake the pacer as soon as a slow UI frame finishes.
        private readonly AutoResetEvent _frameCompleted = new AutoResetEvent(false);
        private readonly AutoResetEvent _pacingChanged = new AutoResetEvent(false);
        private Thread _frameThread;
        private int _pending;
        private int _targetFps;
        private int _minimized;
        private long _queuedAt;
        private long _dispatchStarted;
        private long _skipped;
        private long _pacingReanchors, _pacingShiftTicks;
        private readonly Action _frameCallback;
        private bool _periodRaised;
        private bool _stopped;
        private readonly FramePacingMetrics _metrics = new FramePacingMetrics();
        private readonly ViewerConfig _cfg;
        private readonly bool _demo;

        public MainForm(ViewerConfig cfg, StartupLoader loader, bool demo)
        {
            _cfg = cfg; _demo = demo;
            _targetFps = Math.Clamp(GameViewer.Core.Config.EngineConfig.Current.Graphics.TargetFrameRate, 30, 144);
            _frameCallback = DispatchFrame;
            Text = BuildTitle();
            {
                // 설정한 크기가 작업 영역(작업 표시줄 제외)의 90% 를 넘으면 그 안으로 줄인다.
                Rectangle wa0 = Screen.PrimaryScreen.WorkingArea;
                ClientSize = new Size(Math.Min(cfg.WindowWidth, Math.Max(640, wa0.Width * 9 / 10)), Math.Min(cfg.WindowHeight, Math.Max(480, wa0.Height * 9 / 10)));
            }
            if (cfg.Slot == 0) StartPosition = FormStartPosition.CenterScreen;
            else
            {
                // 같은 PC 에서 여러 창을 띄웠을 때 서로 가리지 않게 슬롯 번호만큼 비껴 놓는다.
                StartPosition = FormStartPosition.Manual;
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int step = 40 * (cfg.Slot % 10);
                int x = wa.Left + Math.Max(0, (wa.Width - Width) / 2) + step;
                int y = wa.Top + Math.Max(0, (wa.Height - Height) / 2) + step;
                Location = new Point(Math.Max(wa.Left, Math.Min(x, wa.Right - 200)), Math.Max(wa.Top, Math.Min(y, wa.Bottom - 120)));
            }
            BackColor = Color.Black;
            MinimumSize = new Size(640, 480);

            _canvas = new GameCanvas(cfg, loader, demo);
            _canvas.Dock = DockStyle.Fill;
            Controls.Add(_canvas);

            Shown += delegate
            {
                _canvas.Focus(); _canvas.Invalidate();
                if (_frameThread != null || _stopped) return;
                try { _periodRaised = timeBeginPeriod(1) == 0; } catch (Exception) { }
                _frameThread = new Thread(FrameLoop) { IsBackground = true, Name = "GameViewer.FramePacer" };
                _frameThread.Start();
            };
            Activated += delegate { _canvas.Invalidate(); };
            Resize += delegate { int minimized = WindowState == FormWindowState.Minimized ? 1 : 0; if (Interlocked.Exchange(ref _minimized, minimized) != minimized && !_stopped) _pacingChanged.Set(); _canvas.ObserveRenderState(); if (WindowState != FormWindowState.Minimized) _canvas.Invalidate(); };
        }

        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

        // UC08CD25: completion-aware pacing. The old absolute-deadline loop could
        // wait until the *next* 33 ms boundary after a 35-45 ms render, producing
        // ~50-66 ms gaps. A finished frame can now start its successor immediately
        // if the target period has already elapsed; no parallel UI frames are queued.
        private void FrameLoop()
        {
            double period = 0;
            double next = Stopwatch.GetTimestamp();
            long postedAt = -1;
            WaitHandle[] waits = { _stop, _frameCompleted, _pacingChanged };
            WaitHandle[] pacingWaits = { _stop, _pacingChanged };
            while (!_stop.WaitOne(0))
            {
                // Never queue a second frame while the UI thread is painting.
                // Waiting on completion also avoids repeatedly posting/skipping
                // deadlines while the UI thread is busy.
                if (Volatile.Read(ref _pending) != 0)
                {
                    if (WaitHandle.WaitAny(waits) == 0) break;
                    continue;
                }

                long now = Stopwatch.GetTimestamp();
                double desired = Stopwatch.Frequency / (double)(Volatile.Read(ref _minimized) != 0 ? 30 : _targetFps);
                if (period != desired)
                {
                    // Mode changes deliberately reset cadence (minimize/restore).
                    period = desired; next = now; postedAt = -1;
                }
                else if (postedAt >= 0)
                {
                    // _pending was cleared only after the UI callback completed.
                    // Read its actual start once, then leave long renders unthrottled
                    // when the next target deadline has already passed.
                    long started = Interlocked.Read(ref _dispatchStarted);
                    double anchored = GameViewer.Core.Logic.RenderWorkPolicy.AnchorFrameDeadline(next, postedAt, started, period);
                    if (anchored > next)
                    {
                        // Count deadlines already elapsed before the late callback
                        // even though the schedule is now re-anchored.
                        if (started >= next)
                            Interlocked.Add(ref _skipped, (long)Math.Floor((started - next) / period) + 1);
                        Interlocked.Increment(ref _pacingReanchors);
                        Interlocked.Add(ref _pacingShiftTicks, (long)Math.Ceiling(anchored - next));
                        next = anchored;
                    }
                    postedAt = -1;
                }
                if (now < next)
                {
                    double remainingMs = (next - now) * 1000.0 / Stopwatch.Frequency;
                    int waitMs = Math.Max(1, (int)Math.Floor(remainingMs - 0.5));
                    if (WaitHandle.WaitAny(pacingWaits, waitMs) == 0) break;
                    continue;
                }

                // Account for deadlines missed by expensive rendering, but do
                // not add another idle period after the frame has completed.
                long due = (long)Math.Floor((now - next) / period) + 1;
                if (due > 1) Interlocked.Add(ref _skipped, due - 1);
                next = GameViewer.Core.Logic.RenderWorkPolicy.NextFrameDeadline(next, now, period);
                if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0)
                {
                    Interlocked.Increment(ref _skipped);
                    continue;
                }
                postedAt = now;
                Interlocked.Exchange(ref _dispatchStarted, -1);
                Interlocked.Exchange(ref _queuedAt, now);
                try { BeginInvoke(_frameCallback); }
                catch (InvalidOperationException)
                {
                    Interlocked.Exchange(ref _pending, 0);
                    break;
                }
            }
        }

        private void DispatchFrame()
        {
            try
            {
                if (!_stopped)
                {
                    long start = Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref _dispatchStarted, start);
                    RunFrame(Interlocked.Read(ref _queuedAt), start);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _pending, 0);
                // A BeginInvoke callback may survive shutdown. Dispose joins the
                // worker and disposes its events on the UI thread.
                if (!_stopped) _frameCompleted.Set();
            }
        }

        private int _ticks;
        private void RunFrame(long queued, long start)
        {
            if (IsDisposed || _canvas.IsDisposed) return;
            _canvas.Tick();
            long tickEnd = Stopwatch.GetTimestamp();
            bool visible = WindowState != FormWindowState.Minimized && _canvas.Visible && _canvas.IsHandleCreated;
            if (visible)
            {
                // Tick already invalidates on every normal/exception path.
                // Update consumes the one pending invalid region without a second request.
                _canvas.Update();
            }
            long end = Stopwatch.GetTimestamp();
            long skipped = Interlocked.Exchange(ref _skipped, 0);
            long reanchors = Interlocked.Exchange(ref _pacingReanchors, 0);
            long shiftTicks = Interlocked.Exchange(ref _pacingShiftTicks, 0);
            if (visible) _metrics.Sample(start, queued, tickEnd, end, skipped, _targetFps, reanchors, shiftTicks);
            else _metrics.Reset();
            if ((_ticks++ & 31) == 0) Text = BuildTitle();
        }

        private string BuildTitle()
        {
            string where = _demo ? "데모" : _cfg.Host + ":" + _cfg.Port;
            return "Game Viewer - " + where + "  존 " + _cfg.ZoneId + "  캐릭터 " + _cfg.CharId;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_stopped)
            {
                _stopped = true;
                _stop.Set();
                _frameThread?.Join(); // Worker only posts asynchronously; it never waits for the UI.
                _stop.Dispose();
                _frameCompleted.Dispose();
                _pacingChanged.Dispose();
                if (_periodRaised) { try { timeEndPeriod(1); } catch (Exception) { } }
            }
            base.Dispose(disposing);
        }
    }
}
