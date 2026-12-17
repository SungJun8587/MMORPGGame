using System.Diagnostics;

namespace Core.Graphics.Chunked;

/// <summary>뷰포트 → 필요한 청크 목록(중심에 가까운 순) 계산.</summary>
public static class ChunkGrid
{
    /// <param name="prefetchRing">뷰포트 바깥으로 추가 선로딩할 청크 링 수.</param>
    public static List<ChunkKey> VisibleChunks(IChunkSource src, double vx, double vy, double vw, double vh,
                                               int prefetchRing = 1)
    {
        int cs = src.ChunkSize;
        int x0 = Math.Max(0, (int)Math.Floor(vx / cs) - prefetchRing);
        int y0 = Math.Max(0, (int)Math.Floor(vy / cs) - prefetchRing);
        int x1 = Math.Min(src.Columns - 1, (int)Math.Floor((vx + vw - 1) / cs) + prefetchRing);
        int y1 = Math.Min(src.Rows - 1, (int)Math.Floor((vy + vh - 1) / cs) + prefetchRing);

        double cx = vx + vw * 0.5, cy = vy + vh * 0.5;
        var list = new List<(ChunkKey Key, double Dist)>();
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            double dx = (x + 0.5) * cs - cx, dy = (y + 0.5) * cs - cy;
            list.Add((new ChunkKey(x, y), dx * dx + dy * dy));
        }
        list.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        var result = new List<ChunkKey>(list.Count);
        foreach (var e in list) result.Add(e.Key);
        return result;
    }
    /// <summary>Split a finite, positive viewport into visible and surrounding keys.</summary>
    public static (List<ChunkKey> Visible, List<ChunkKey> Prefetch) SplitChunks(
        IChunkSource src, double vx, double vy, double vw, double vh, int prefetchRing = 1)
    {
        ArgumentNullException.ThrowIfNull(src);
        if (!double.IsFinite(vx) || !double.IsFinite(vy) || !double.IsFinite(vw) ||
            !double.IsFinite(vh) || vw <= 0 || vh <= 0 || prefetchRing < 0 ||
            !double.IsFinite(vx + vw) || !double.IsFinite(vy + vh))
            throw new ArgumentOutOfRangeException(nameof(vw));
        int cs = src.ChunkSize;
        if (cs <= 0) throw new ArgumentOutOfRangeException(nameof(src));
        double left = Math.Max(0, vx), top = Math.Max(0, vy);
        double right = Math.Min(src.Width, vx + vw), bottom = Math.Min(src.Height, vy + vh);
        if (right <= left || bottom <= top) return (new(), new());
        int x0 = (int)Math.Floor(left / cs), y0 = (int)Math.Floor(top / cs);
        int x1 = (int)Math.Ceiling(right / cs) - 1, y1 = (int)Math.Ceiling(bottom / cs) - 1;
        var visible = new List<ChunkKey>();
        var prefetch = new List<ChunkKey>();
        var candidates = new List<(ChunkKey Key, double Distance, bool Visible)>();
        double cx = left + (right-left)*0.5, cy = top + (bottom-top)*0.5;
        for (int y = (int)Math.Max(0L, (long)y0-prefetchRing);
             y <= Math.Min(src.Rows-1L, (long)y1+prefetchRing); y++)
        for (int x = (int)Math.Max(0L, (long)x0-prefetchRing);
             x <= Math.Min(src.Columns-1L, (long)x1+prefetchRing); x++)
        {
            double dx = (x+0.5)*cs-cx, dy = (y+0.5)*cs-cy;
            candidates.Add((new ChunkKey(x,y), dx*dx+dy*dy,
                x>=x0 && x<=x1 && y>=y0 && y<=y1));
        }
        candidates.Sort((a,b) => a.Distance.CompareTo(b.Distance));
        foreach (var c in candidates) (c.Visible ? visible : prefetch).Add(c.Key);
        return (visible, prefetch);
    }

}

/// <summary>
/// 우선순위 기반 비동기 청크 로더.
/// - Request()가 호출될 때마다 "원하는 목록"이 통째로 교체되어, 화면에서 벗어난 대기 작업은 자동 폐기된다.
/// - 이미 캐시에 있거나 로딩 중인 청크는 중복 요청하지 않는다.
/// - 동시 로딩 수는 maxParallel 로 제한한다.
/// </summary>
public sealed class ChunkLoader : IDisposable, IAsyncDisposable
{
    private readonly IChunkSource _source;
    private readonly ChunkCache _cache;
    private readonly object _gate = new();
    private PriorityQueue<ChunkKey, int> _queue = new();
    private sealed class Flight
    {
        public readonly CancellationTokenSource Cancellation;
        public Task? CancelTask;
        public bool Invalidated;
        public long QueuedAt, StartedAt, CancelAt;
        public bool VisibleAtDispatch;
        public Flight(CancellationToken shutdown)
            => Cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
    }
    private readonly Dictionary<ChunkKey, Flight> _loading = new();
    private Dictionary<ChunkKey, int> _ranks = new();
    private long _cancelRequested, _cancelCompleted, _cancelRequeued;
    private long _coalesced, _reusedFlights, _invalidations;

    public (long Coalesced, long ReusedFlights, long Invalidations) GetDeduplicationSnapshot()
    {
        lock (_gate) return (_coalesced, _reusedFlights, _invalidations);
    }

    /// <summary>Call after publishing a source edit. All source edits must use this protocol.
    /// Existing leases remain valid snapshots; consumers must reacquire after invalidation.</summary>
    public bool Invalidate(ChunkKey key)
    {
        lock (_gate)
        {
            if (_retryStopped || _cache.IsDisposed) return false;
            Increment(ref _invalidations);
            _retry.Remove(key);
            ArmRetryLocked();
            _cache.Remove(key);
            if (_loading.TryGetValue(key, out var work))
            {
                work.Invalidated = true;
                if (work.CancelTask == null)
                {
                    work.CancelAt = Stopwatch.GetTimestamp();
                    work.CancelTask = work.Cancellation.CancelAsync();
                    Increment(ref _cancelRequested);
                }
            }
            else if (_desired.Contains(key))
            {
                // Rebuild to avoid inserting a second pending entry for this key.
                RebuildPendingLocked();
            }
            TrackPendingLocked();
            WakeLocked();
            return true;
        }
    }

    private void RebuildPendingLocked()
    {
        _queue.Clear();
        _prefetch.Clear();
        foreach (var key in _desired)
            if (!_loading.ContainsKey(key) && !_cache.Contains(key) && !RetryBlockedLocked(key))
                (_visible.Contains(key) ? _queue : _prefetch).Enqueue(key, _ranks[key]);
    }

    public (long Requested, long Completed, long Requeued) GetCancellationSnapshot()
    {
        lock (_gate) return (_cancelRequested, _cancelCompleted, _cancelRequeued);
    }
    private static void Increment(ref long value)
    {
        if (value < long.MaxValue) value++;
    }
    private HashSet<ChunkKey> _desired = new();
    private HashSet<ChunkKey> _visible = new();
    private PriorityQueue<ChunkKey, int> _prefetch = new();
    private long _generation;
    private long _staleCompletions;

    public (long Generation, int Desired, int Pending, int Loading, long StaleCompletions)
        GetRequestSnapshot()
    {
        lock (_gate)
            return (_generation, _desired.Count, _queue.Count + _prefetch.Count, _loading.Count, _staleCompletions);
    }
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;
    private int _parallelLimit, _prefetchLimit;
    private long _dispatches, _emptyWakes;
    private readonly Dictionary<ChunkKey, long> _queuedAt = new();
    private readonly StreamingMetrics _metrics = new();
    public ChunkStreamingSnapshot GetStreamingSnapshot()
    {
        lock (_gate)
            return _metrics.Snapshot(_workers.Length, _loading.Count,
                _queue.Count + _prefetch.Count);
    }

    private void TrackDispatchLocked(ChunkKey key, Flight flight)
    {
        long now = Stopwatch.GetTimestamp();
        flight.StartedAt = now;
        flight.QueuedAt = _queuedAt.Remove(key, out var queued) ? queued : now;
        flight.VisibleAtDispatch = _visible.Contains(key);
        _metrics.Dispatch(now, flight.QueuedAt, flight.VisibleAtDispatch);
    }

    private void TrackPendingLocked()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var key in _queuedAt.Keys.ToArray())
            if (!_desired.Contains(key) || _loading.ContainsKey(key) ||
                _cache.Contains(key) || RetryBlockedLocked(key))
                _queuedAt.Remove(key);
        foreach (var entry in _queue.UnorderedItems)
            _queuedAt.TryAdd(entry.Element, now);
        foreach (var entry in _prefetch.UnorderedItems)
            _queuedAt.TryAdd(entry.Element, now);
    }
    private sealed record RetryState(int Failures, long Due, bool Terminal);
    private readonly Dictionary<ChunkKey, RetryState> _retry = new();
    private readonly Timer _retryTimer;
    private bool _retryStopped;
    private Task? _shutdown;
    private static readonly AsyncLocal<ChunkLoader?> WorkerContext = new();
    private long _subscriberFaults, _workerFaults;

    public (bool Stopping, bool Stopped, long SubscriberFaults, long WorkerFaults)
        GetLifecycleSnapshot()
    {
        lock (_gate) return (_retryStopped, _shutdown?.IsCompleted ?? false,
            _subscriberFaults, _workerFaults);
    }

    // Callbacks are admitted under the gate, but invoked outside it.
    // Shutdown joins workers, including any already admitted callback.
    private void Notify(ChunkKey key, Exception? failure, bool ready)
    {
        Delegate? handlers = ready ? (Delegate?)ChunkReady : ChunkFailed;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            lock (_gate)
            {
                if (_retryStopped || _cache.IsDisposed || !_desired.Contains(key)) return;
                if (ready && !_cache.Contains(key)) return;
            }
            try
            {
                if (ready) ((Action<ChunkKey>)handler)(key);
                else ((Action<ChunkKey, Exception>)handler)(key, failure!);
            }
            catch (Exception)
            {
                lock (_gate) Increment(ref _subscriberFaults);
            }
        }
    }
    private long _readFailures, _retryScheduled, _retryDispatches, _retryRecovered, _retryExhausted;

    public (long Failures, long Scheduled, long Dispatched, long Recovered,
        long Exhausted, int Tracked) GetRetrySnapshot()
    {
        lock (_gate) return (_readFailures, _retryScheduled, _retryDispatches,
            _retryRecovered, _retryExhausted, _retry.Count);
    }

    private bool RetryBlockedLocked(ChunkKey key) =>
        _retry.TryGetValue(key, out var r) && (r.Terminal || r.Due > Environment.TickCount64);

    private void ArmRetryLocked()
    {
        if (_retryStopped) return;
        long now = Environment.TickCount64, due = long.MaxValue;
        foreach (var r in _retry.Values)
            if (!r.Terminal && r.Due > 0) due = Math.Min(due, r.Due);
        _retryTimer.Change(due == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(due-now, 1, 2000),
            Timeout.Infinite);
    }

    private void RetryTick(object? state)
    {
        try { RetryTickCore(); }
        catch (Exception) { lock (_gate) Increment(ref _workerFaults); }
    }

    private void RetryTickCore()
    {
        lock (_gate)
        {
            if (_retryStopped || _cache.IsDisposed) return;
            foreach (var key in _retry.Keys.ToArray())
            {
                var r = _retry[key];
                if (!r.Terminal && r.Due > 0 && r.Due <= Environment.TickCount64)
                {
                    _retry[key] = r with { Due = 0 };
                    if (_desired.Contains(key) && !_loading.ContainsKey(key) && !_cache.Contains(key))
                    {
                        var queue = _visible.Contains(key) ? _queue : _prefetch;
                        if (!queue.UnorderedItems.Any(e => e.Element == key))
                            queue.Enqueue(key, _ranks[key]);
                    }
                }
            }
            TrackPendingLocked();
            WakeLocked();
            ArmRetryLocked();
        }
    }

    private void RecordFailureLocked(ChunkKey key, Exception ex)
    {
        Increment(ref _readFailures);
        if (!_desired.Contains(key) || _cache.IsDisposed || _retryStopped) return;
        int count = _retry.TryGetValue(key, out var prior) ? prior.Failures + 1 : 1;
        // InvalidDataException and missing files require an explicit edit/re-entry.
        bool transient = ex is IOException && ex is not InvalidDataException &&
            ex is not FileNotFoundException && ex is not DirectoryNotFoundException;
        bool terminal = !transient || count >= 4;
        _retry[key] = new(count, terminal ? long.MaxValue :
            Environment.TickCount64 + 100L * (1 << (count-1)), terminal);
        if (terminal) Increment(ref _retryExhausted);
        else Increment(ref _retryScheduled);
        ArmRetryLocked();
    }

    /// <summary>Adjust admission limits; running reads are not interrupted.
    /// Reserve one slot for visible work whenever parallelLimit exceeds one.</summary>
    public void SetConcurrencyLimits(int parallelLimit, int prefetchLimit)
    {
        if (parallelLimit < 1 || parallelLimit > _workers.Length)
            throw new ArgumentOutOfRangeException(nameof(parallelLimit));
        if (prefetchLimit < 0 || prefetchLimit > Math.Max(1, parallelLimit - 1))
            throw new ArgumentOutOfRangeException(nameof(prefetchLimit));
        lock (_gate)
        {
            if (_retryStopped) return;
            _parallelLimit = parallelLimit;
            _prefetchLimit = prefetchLimit;
            WakeLocked();
        }
    }

    public (int Workers, int ParallelLimit, int PrefetchLimit, int Active,
        int NonVisibleActive, long Dispatches, long EmptyWakes) GetSchedulerSnapshot()
    {
        lock (_gate) return (_workers.Length, _parallelLimit, _prefetchLimit,
            _loading.Count, NonVisibleLoadingLocked(), _dispatches, _emptyWakes);
    }

    private int NonVisibleLoadingLocked()
    {
        int count = 0;
        foreach (var key in _loading.Keys)
            if (!_visible.Contains(key)) count++;
        return count;
    }

    private bool CanPrefetchLocked() =>
        _loading.Count < _parallelLimit &&
        NonVisibleLoadingLocked() < _prefetchLimit &&
        !HasVisibleLoadingLocked();

    /// <summary>로딩 완료 알림(워커 스레드에서 호출됨). 실제 데이터는 Cache.TryGet 으로 가져간다.</summary>
    public event Action<ChunkKey>? ChunkReady;
    public event Action<ChunkKey, Exception>? ChunkFailed;

    public ChunkCache Cache => _cache;

    public ChunkLoader(IChunkSource source, ChunkCache cache, int maxParallel = 0)
    {
        _source = source;
        _cache = cache;
        if (maxParallel <= 0) maxParallel = Math.Clamp(Environment.ProcessorCount, 2, 8);
        _retryTimer = new Timer(RetryTick, null, Timeout.Infinite, Timeout.Infinite);
        _workers = new Task[maxParallel];
        _parallelLimit = maxParallel;
        _prefetchLimit = Math.Max(1, maxParallel - 1);
        for (int i = 0; i < _workers.Length; i++)
            _workers[i] = Task.Run(WorkerLoopAsync);
    }

    /// <summary>ordered: 우선순위 순(앞이 가장 급함). ChunkGrid.VisibleChunks 결과를 그대로 넘기면 된다.</summary>
    public void Request(IReadOnlyList<ChunkKey> ordered)
    {
        RequestGeneration(ordered);
    }

    /// <summary>Legacy ordered requests are treated as visible.</summary>
    public long RequestGeneration(IReadOnlyList<ChunkKey> ordered)
        => RequestGeneration(ordered, Array.Empty<ChunkKey>());

    /// <summary>Replace visible and prefetch requests; visible wins on overlap.</summary>
    public long RequestGeneration(IReadOnlyList<ChunkKey> visible, IReadOnlyList<ChunkKey> prefetch)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(prefetch);
        lock (_gate)
        {
            if (_retryStopped) return _generation;
            long next = checked(_generation + 1);
            var ranks = new Dictionary<ChunkKey, int>();
            var visibleKeys = new HashSet<ChunkKey>();
            var desired = new HashSet<ChunkKey>();
            var pending = new PriorityQueue<ChunkKey, int>();
            var ahead = new PriorityQueue<ChunkKey, int>();
            if (!_cache.IsDisposed)
            {
                for (int rank = 0; rank < visible.Count; rank++)
                {
                    var k = visible[rank];
                    if (!visibleKeys.Add(k)) { Increment(ref _coalesced); continue; }
                    desired.Add(k);
                    ranks.Add(k, rank);
                    if (_loading.TryGetValue(k, out var active))
                    {
                        if (active.CancelTask == null) Increment(ref _reusedFlights);
                    }
                    else if (!_cache.Contains(k) && !RetryBlockedLocked(k)) pending.Enqueue(k, rank);
                }
                for (int rank = 0; rank < prefetch.Count; rank++)
                {
                    var k = prefetch[rank];
                    if (!desired.Add(k)) { Increment(ref _coalesced); continue; }
                    ranks.Add(k, rank);
                    if (_loading.TryGetValue(k, out var active))
                    {
                        if (active.CancelTask == null) Increment(ref _reusedFlights);
                    }
                    else if (!_cache.Contains(k) && !RetryBlockedLocked(k)) ahead.Enqueue(k, rank);
                }
            }
            _cache.SetVisibleChunks(visibleKeys);
            _visible = visibleKeys;
            _queue = pending;
            _prefetch = ahead;
            _desired = desired;
            _generation = next;
            _ranks = ranks;
            foreach (var key in _retry.Keys.ToArray())
                if (!desired.Contains(key)) _retry.Remove(key);
            ArmRetryLocked();
            foreach (var pair in _loading)
            {
                if (desired.Contains(pair.Key) || pair.Value.CancelTask != null) continue;
                // .NET 8 CancelAsync marks the token synchronously, but runs callbacks asynchronously.
                pair.Value.CancelAt = Stopwatch.GetTimestamp();
                pair.Value.CancelTask = pair.Value.Cancellation.CancelAsync();
                Increment(ref _cancelRequested);
            }
            TrackPendingLocked();
            WakeLocked();
            return next;
        }
    }

    public (int VisibleDesired, int VisiblePending, int PrefetchPending,
            int VisibleLoading, int PrefetchLoading) GetPrioritySnapshot()
    {
        lock (_gate)
        {
            int visibleLoading = 0;
            foreach (var key in _loading.Keys)
                if (_visible.Contains(key)) visibleLoading++;
            return (_visible.Count, _queue.Count, _prefetch.Count,
                    visibleLoading, _loading.Count - visibleLoading);
        }
    }

    private bool HasVisibleLoadingLocked()
    {
        foreach (var key in _loading.Keys)
            if (_visible.Contains(key)) return true;
        return false;
    }

    private void WakeLocked()
    {
        if (!_retryStopped && !_cache.IsDisposed &&
            _loading.Count < _parallelLimit &&
            (_queue.Count > 0 || (_prefetch.Count > 0 && CanPrefetchLocked()))
            && _signal.CurrentCount == 0)
            _signal.Release();
    }

    private bool TryDequeue(out ChunkKey key, out Flight? flight)
    {
        lock (_gate)
        {
            if (_cache.IsDisposed || _retryStopped) { _queue.Clear(); _prefetch.Clear(); }
            while (_loading.Count < _parallelLimit && _queue.TryDequeue(out key, out _))
            {
                if (_loading.ContainsKey(key) || _cache.Contains(key) || RetryBlockedLocked(key))
                {
                    _queuedAt.Remove(key);
                    continue;
                }
                if (_retry.TryGetValue(key, out var retry))
                {
                    _retry[key] = retry with { Due = 0 };
                    Increment(ref _retryDispatches);
                }
                flight = new Flight(_cts.Token);
                _loading.Add(key, flight);
                TrackDispatchLocked(key, flight);
                Increment(ref _dispatches);
                WakeLocked();
                return true;
            }
            if (CanPrefetchLocked())
            {
                while (_prefetch.TryDequeue(out key, out _))
                {
                    if (_loading.ContainsKey(key) || _cache.Contains(key) || RetryBlockedLocked(key))
                {
                    _queuedAt.Remove(key);
                    continue;
                }
                if (_retry.TryGetValue(key, out var retry))
                {
                    _retry[key] = retry with { Due = 0 };
                    Increment(ref _retryDispatches);
                }
                    flight = new Flight(_cts.Token);
                _loading.Add(key, flight);
                TrackDispatchLocked(key, flight);
                    Increment(ref _dispatches);
                    WakeLocked();
                    return true;
                }
            }
        }
        key = default;
        flight = null;
        return false;
    }

    private Task? RetireLocked(ChunkKey key, Flight work, CancellationToken ct)
    {
        var cancellation = work.CancelTask;
        if (!_loading.TryGetValue(key, out var current) || !ReferenceEquals(current, work))
            return cancellation;
        _loading.Remove(key);
        long now = Stopwatch.GetTimestamp();
        _metrics.Retire(now, work.CancelAt);
        if (cancellation != null)
        {
            Increment(ref _cancelCompleted);
            if (!_retryStopped && !ct.IsCancellationRequested && !_cache.IsDisposed &&
                _desired.Contains(key) && !_cache.Contains(key))
            {
                (_visible.Contains(key) ? _queue : _prefetch).Enqueue(key, _ranks[key]);
                _queuedAt[key] = now;
                Increment(ref _cancelRequeued);
            }
        }
        if (!ct.IsCancellationRequested) WakeLocked();
        return cancellation;
    }

    private async Task WorkerLoopAsync()
    {
        var previous = WorkerContext.Value;
        WorkerContext.Value = this;
        try
        {
            await WorkerAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Unexpected infrastructure faults are observable; do not spin on them.
            lock (_gate) Increment(ref _workerFaults);
        }
        finally { WorkerContext.Value = previous; }
    }

    private async Task WorkerAsync()
    {
        var ct = _cts.Token;
        while (true)
        {
            try { await _signal.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (!TryDequeue(out var key, out var flight))
            {
                lock (_gate) Increment(ref _emptyWakes);
                continue;
            }
            var work = flight!;
            var token = work.Cancellation.Token;
            bool ok = false;
            Exception? failure = null;
            Task? cancellation = null;
            bool retired = false;
            bool readCompleted = false;
            long readEnd = 0;
            try
            {
                var buf = await _source.ReadChunkAsync(key, token).ConfigureAwait(false);
                readEnd = Stopwatch.GetTimestamp();
                readCompleted = true;
                lock (_gate)
                {
                    if (!_loading.TryGetValue(key, out var current) || !ReferenceEquals(current, work) ||
                        _retryStopped || work.Invalidated || !_desired.Contains(key) || token.IsCancellationRequested)
                    {
                        buf.Release();
                        Increment(ref _staleCompletions);
                    }
                    else
                    {
                        try { ok = _cache.TryAddOwned(key, buf); }
                        catch { buf.Release(); throw; }
                        if (_retry.Remove(key) && ok) Increment(ref _retryRecovered);
                    }
                    _metrics.ReadFinished(work.StartedAt, readEnd);
                    if (ok) _metrics.Admitted(work.QueuedAt, Stopwatch.GetTimestamp());
                    cancellation = RetireLocked(key, work, ct);
                    retired = true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { failure = ex; }
            finally
            {
                lock (_gate)
                {
                    if (!retired)
                    {
                        _metrics.ReadFinished(work.StartedAt,
                            readEnd != 0 ? readEnd : Stopwatch.GetTimestamp());
                        if (!_retryStopped && !readCompleted && failure != null && !token.IsCancellationRequested &&
                            !work.Invalidated && _loading.TryGetValue(key, out var active) &&
                            ReferenceEquals(active, work))
                            RecordFailureLocked(key, failure);
                        cancellation = RetireLocked(key, work, ct);
                    }
                }
                // Do not dispose the CTS while CancelAsync callbacks are running.
                try
                {
                    if (cancellation != null) await cancellation.ConfigureAwait(false);
                }
                catch (Exception ex) { failure ??= ex; }
                finally { work.Cancellation.Dispose(); }
            }
            if (ct.IsCancellationRequested) return;
            if (failure != null) Notify(key, failure, false);
            bool notify;
            lock (_gate) notify = ok && _desired.Contains(key) && !_cache.IsDisposed && _cache.Contains(key);
            if (notify) Notify(key, null, true);
        }
    }

    private Task BeginShutdown()
    {
        lock (_gate)
        {
            if (_shutdown != null) return _shutdown;
            _retryStopped = true;
            _queue.Clear();
            _prefetch.Clear();
            _desired.Clear();
            _visible.Clear();
            _ranks.Clear();
            _queuedAt.Clear();
            _retry.Clear();
            _cache.SetVisibleChunks(Array.Empty<ChunkKey>());
            // Run cancellation outside the gate; suppress inherited worker context
            // by explicitly setting it in the shutdown routine.
            _shutdown = Task.Run(ShutdownAsync);
            return _shutdown;
        }
    }

    private async Task ShutdownAsync()
    {
        var previous = WorkerContext.Value;
        WorkerContext.Value = this;
        try
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); }
            catch (Exception) { lock (_gate) Increment(ref _workerFaults); }
            await _retryTimer.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                ChunkReady = null;
                ChunkFailed = null;
                _cts.Dispose();
                _signal.Dispose();
            }
            WorkerContext.Value = previous;
        }
    }

    // A worker/source/callback may request shutdown, but cannot join itself.
    public void Dispose()
    {
        var task = BeginShutdown();
        if (!ReferenceEquals(WorkerContext.Value, this))
            task.GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        var task = BeginShutdown();
        return ReferenceEquals(WorkerContext.Value, this)
            ? ValueTask.CompletedTask : new ValueTask(task);
    }
}
