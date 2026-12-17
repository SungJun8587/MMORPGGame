using System.Diagnostics;

namespace Core.Graphics.Chunked;

public readonly record struct StreamingLatency(int Samples, double P50Ms,
    double P95Ms, double P99Ms, double MaxMs);

public readonly record struct ChunkStreamingSnapshot(
    long Dispatches, long VisibleDispatches, long PrefetchDispatches,
    long Retired, long Admitted, int Workers, int Active, int Pending,
    double LifetimeAdmissionsPerSecond, double LifetimeSlotUtilization,
    StreamingLatency Queue, StreamingLatency Read, StreamingLatency Admission,
    StreamingLatency Cancellation);

// All methods are called under ChunkLoader's gate. No per-sample allocation.
internal sealed class StreamingMetrics
{
    private sealed class Window
    {
        private readonly long[] _values = new long[512];
        private int _next, _count;
        public void Add(long ticks)
        {
            _values[_next] = Math.Max(0, ticks);
            _next = (_next + 1) % _values.Length;
            _count = Math.Min(_count + 1, _values.Length);
        }
        public StreamingLatency Snapshot()
        {
            if (_count == 0) return default;
            var copy = new long[_count];
            Array.Copy(_values, copy, _count);
            Array.Sort(copy);
            double At(double p) => copy[(int)Math.Ceiling(p * _count)-1]
                * 1000.0 / Stopwatch.Frequency;
            return new(_count, At(.5), At(.95), At(.99), At(1));
        }
    }

    private readonly Window _queue = new(), _read = new(), _admission = new(), _cancel = new();
    private readonly long _created = Stopwatch.GetTimestamp();
    private long _last;
    private double _slotTicks;
    private int _active;
    private long _dispatches, _visible, _prefetch, _retired, _admitted;
    private static void Inc(ref long n) { if (n < long.MaxValue) n++; }
    private void Integrate(long now)
    {
        _slotTicks += (double)Math.Max(0, now - (_last == 0 ? _created : _last)) * _active;
        _last = now;
    }
    public void Dispatch(long now, long queued, bool visible)
    {
        Integrate(now);
        _active++;
        Inc(ref _dispatches);
        if (visible) Inc(ref _visible); else Inc(ref _prefetch);
        _queue.Add(now - queued);
    }
    public void ReadFinished(long start, long end) => _read.Add(end - start);
    public void Admitted(long queued, long now)
    {
        Inc(ref _admitted);
        _admission.Add(now - queued);
    }
    public void Retire(long now, long cancel)
    {
        Integrate(now);
        _active--;
        Inc(ref _retired);
        if (cancel != 0) _cancel.Add(now - cancel);
    }
    public ChunkStreamingSnapshot Snapshot(int workers, int active, int pending)
    {
        long now = Stopwatch.GetTimestamp();
        Integrate(now);
        double elapsed = Math.Max(1, now - _created);
        return new(_dispatches, _visible, _prefetch, _retired, _admitted,
            workers, active, pending, _admitted * (double)Stopwatch.Frequency / elapsed,
            Math.Clamp(_slotTicks / elapsed / workers, 0, 1),
            _queue.Snapshot(), _read.Snapshot(), _admission.Snapshot(), _cancel.Snapshot());
    }
}
