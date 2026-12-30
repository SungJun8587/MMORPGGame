using System;
using System.Diagnostics;
using System.Globalization;

namespace GameViewer.App
{
    // UI-thread-only sampling; bounded buffers and no per-frame allocations.
    internal sealed class FramePacingMetrics
    {
        private readonly bool _enabled = GameViewer.Core.Config.EngineConfig.Current.Diagnostics.EnablePerformanceLog;
        private readonly double[] _intervals = new double[512];
        private int _count, _frames, _over20, _over33;
        private long _last, _window, _allocated, _skipped;
        private int _over50, _over250, _overTargetWork;
        private long _lastEnd, _reanchors, _shiftTicks;
        private double _afterWorkGap, _afterWorkPeak;
        private int _gapSamples;
        private int _gc0, _gc1, _gc2;
        private double _tick, _render, _queue, _max, _intervalSum, _queuePeak, _renderPeak;
        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        public void Reset()
        {
            _count = _frames = _over20 = _over33 = _over50 = _over250 = 0;
            _skipped = 0;
            _last = _window = _lastEnd = 0;
            _reanchors = _shiftTicks = 0;
            _overTargetWork = _gapSamples = 0;
            _afterWorkGap = _afterWorkPeak = 0;
            _allocated = GC.GetAllocatedBytesForCurrentThread();
            _gc0 = GC.CollectionCount(0);
            _gc1 = GC.CollectionCount(1);
            _gc2 = GC.CollectionCount(2);
            _tick = _render = _queue = _max = _intervalSum = _queuePeak = _renderPeak = 0;
        }
        public void Sample(long start, long queued, long tickEnd, long end, long skipped,
            int targetFps, long reanchors, long shiftTicks)
        {
            if (!_enabled) return;
            if (_window == 0) { Reset(); _window = start; }
            _skipped += skipped;
            _reanchors += reanchors;
            _shiftTicks += shiftTicks;
            if (Ms(end - start) > 1000.0 / Math.Max(1, targetFps)) ++_overTargetWork;
            if (_lastEnd != 0)
            {
                double gap = Ms(Math.Max(0, start - _lastEnd));
                _afterWorkGap += gap; _afterWorkPeak = Math.Max(_afterWorkPeak, gap); ++_gapSamples;
            }
            _lastEnd = end;
            if (_last != 0)
            {
                double ms = Ms(start - _last);
                _intervals[_count++] = ms;
                _intervalSum += ms;
                _max = Math.Max(_max, ms);
                if (ms > 20) ++_over20;
                if (ms > 33.333) ++_over33;
                if (ms > 50) ++_over50;
                if (ms > 250) ++_over250;
            }
            _last = start;
            ++_frames;
            _tick += Ms(tickEnd - start);
            _render += Ms(end - tickEnd);
            _queue += Ms(start - queued);
            _queuePeak = Math.Max(_queuePeak, Ms(start - queued));
            _renderPeak = Math.Max(_renderPeak, Ms(end - tickEnd));
            double elapsed = Ms(start - _window);
            if (_count < 1 || (elapsed < 2000 && _count < _intervals.Length)) return;
            Array.Sort(_intervals, 0, _count);
            double p95 = _intervals[Math.Max(0, (int)Math.Ceiling(_count * .95) - 1)];
            double p99 = _intervals[Math.Max(0, (int)Math.Ceiling(_count * .99) - 1)];
            int tail = Math.Max(1, (int)Math.Ceiling(_count * .01));
            double slow = 0;
            for (int i = _count - tail; i < _count; i++) slow += _intervals[i];
            long allocated = GC.GetAllocatedBytesForCurrentThread() - _allocated;
            int gc0 = GC.CollectionCount(0) - _gc0;
            int gc1 = GC.CollectionCount(1) - _gc1;
            int gc2 = GC.CollectionCount(2) - _gc2;
            GameCanvas.WritePerformanceLog(FormattableString.Invariant(
                $"PACING samples={_count} fps={1000 * _count / Math.Max(_intervalSum, 0.001):F1} avgMs={_intervalSum / _count:F2} low1={1000 * tail / Math.Max(slow, 0.000001):F1} p95Ms={p95:F2} p99Ms={p99:F2} maxMs={_max:F2} tickAvgMs={_tick / _frames:F2} paintUpdateAvgMs={_render / _frames:F2} queueAvgMs={_queue / _frames:F2} queuePeakMs={_queuePeak:F2} paintPeakMs={_renderPeak:F2} over20={_over20} over33={_over33} over50={_over50} over250={_over250} skipped={_skipped} uiAllocBytes={allocated} uiAllocKiBPerSec={allocated / 1024.0 * 1000 / Math.Max(elapsed, 0.001):F1} gc0={gc0} gc1={gc1} gc2={gc2} rp119TargetFps={targetFps} rp119OverTargetWork={_overTargetWork} rp119AfterWorkGapMs={_afterWorkGap/Math.Max(1,_gapSamples):F2} rp119AfterWorkPeakMs={_afterWorkPeak:F2} rp119QueueReanchors={_reanchors} rp119ShiftMs={Ms(_shiftTicks):F2}"));
            Reset();
            _window = _last = start;
            _lastEnd = end;
        }
    }
}
