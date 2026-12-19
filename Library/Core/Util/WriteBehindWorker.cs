// WriteBehindWorker.cs : WriteBehindQueue 를 전용 스레드로 비워 저장 함수에 넘기는 쓰기 지연 워커.
using System;
using System.Collections.Generic;
using System.Threading;

namespace Core.Util;

/// <summary>
/// DB 저장 같은 느린 쓰기를 호출 스레드 밖으로 빼는 워커. <see cref="WriteBehindQueue{TKey,TValue}"/>에 같은 키를 합쳐 모으고,
/// 전용 스레드가 flushIntervalMs 이상 묵은 것을 최대 batchSize개씩 꺼내 저장 함수에 넘긴다.
///  - 읽기: 아직 저장 중이거나 대기 중인 최신 값을 <see cref="TryGetPending"/>으로 먼저 볼 수 있다(방금 저장한 값을 옛 저장소 값으로 읽는 일이 없게).
///  - 실패: 묶음 저장이 실패하면 한 건씩 나눠 다시 시도해 문제 있는 한 건 때문에 전체가 막히지 않게 하고, 한 건이 maxAttempts번 실패하면 버린다.
///    실패 뒤에는 <see cref="BackoffState"/>로 쉬었다가(retryBackoffMs부터 maxBackoffMs까지 두 배씩) 다시 시도한다.
///  - 종료: Dispose 는 남은 것을 모두 내려 쓸 때까지 shutdownTimeoutMs 안에서 기다린다. Flush 는 같은 일을 종료 없이 한다.
///    Flush/Dispose 가 기다리는 동안에는 백오프가 남아 있어도 1초에 한 번(Dispose 시작 직후에는 바로) 확인 저장을 해서, 복구된 저장소에 지체 없이 내려 쓴다.
///    확인 저장의 실패는 시도 횟수에 세지 않고 백오프도 늘리지 않으므로, 저장소가 죽어 있는 동안 재시도 횟수가 소진돼 데이터가 버려지지 않는다.
///    못 내려 쓴 것은 제한 시간이 끝날 때 로그로 남고 Pending 으로 보인다.
/// 값은 넣은 뒤 바뀌지 않아야 한다(호출자가 복사해서 넣는다). 저장 함수는 워커 스레드에서 불리며 실패하면 예외를 던진다.
/// 큐 대기가 늘어도 키 수 이상 쌓이지 않는다. 장애가 길어질 때의 메모리는 maxPending(대기 + 저장 중 키 수 상한)으로 묶는다:
/// 상한에 닿으면 새 키의 Enqueue 만 false 를 돌려주고(<see cref="Rejected"/>), 이미 있는 키의 갱신과 실패한 저장의 되돌리기는 항상 받는다.
/// </summary>
public sealed class WriteBehindWorker<TKey, TValue> : IDisposable where TKey : notnull
{
    private readonly string _name;
    private readonly Action<IReadOnlyList<KeyValuePair<TKey, TValue>>, CancellationToken> _saveBatch;
    private readonly Action<TKey, TValue, CancellationToken> _saveOne;
    private readonly int _flushIntervalMs;
    private readonly int _batchSize;
    private readonly int _maxAttempts;
    private readonly Func<Exception, bool>? _isOutage;
    private readonly int _shutdownTimeoutMs;
    private readonly int _pollMs;
    private readonly WriteBehindQueue<TKey, TValue> _queue;
    private readonly Comparison<TValue>? _compareVersion;
    private readonly Func<TValue, TValue, bool>? _compatibleEqualVersion;
    private readonly bool _rejectOlder;
    private long _versionRejected;
    public long VersionRejected => Interlocked.Read(ref _versionRejected);
    private readonly BackoffState _backoff;
    private readonly object _lock = new object();
    private readonly Dictionary<TKey, TValue> _inflight = new Dictionary<TKey, TValue>();      // 저장하러 꺼냈지만 아직 끝나지 않은 것
    private readonly Dictionary<TKey, int> _attempts = new Dictionary<TKey, int>();             // 연속 실패 횟수(실패한 키만)
    private readonly HashSet<TKey> _lostKeys = new HashSet<TKey>();                            // 마지막 값을 버렸고 그 뒤 저장에 성공하지 못한 키
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly Thread _worker;
    private bool _stopping;
    private bool _flushNow;
    private int _flushWaiters;          // Flush 계열에서 지금 기다리는 호출 수
    private long _nextProbeMs;          // 백오프 중 확인 저장을 다시 할 수 있는 시각
    private const int ProbeIntervalMs = 1000;
    private long _saved, _failedBatches, _dropped, _rejected, _lastFlushMs, _maxFlushMs;
    private readonly int _maxPending;

    /// <param name="name">스레드 이름과 로그 머리말.</param>
    /// <param name="saveBatch">여러 건을 한 번에 저장한다(가능하면 한 트랜잭션). 하나라도 실패하면 예외.</param>
    /// <param name="saveOne">한 건을 저장한다. 묶음이 실패했을 때 건별 재시도에 쓴다. 실패하면 예외.</param>
    /// <param name="flushIntervalMs">키가 처음 들어온 뒤 이만큼 묵으면 내려 쓴다(그동안 같은 키는 합쳐진다).</param>
    /// <param name="batchSize">한 번에 저장할 최대 건수.</param>
    /// <param name="maxAttempts">한 건이 연속으로 이만큼 실패하면 버린다.</param>
    /// <param name="shutdownTimeoutMs">Dispose 가 남은 것을 비우려고 기다리는 최대 시간.</param>
    /// <param name="retryBackoffMs">실패 뒤 첫 대기 시간. 실패가 이어지면 두 배씩 늘어난다.</param>
    /// <param name="maxBackoffMs">대기 시간 상한.</param>
    /// <param name="compareVersion">Optional pure comparison under the worker lock. Older queued/inflight values are ignored; equal versions retain last-arrival semantics. No committed watermark is retained.</param>
    /// <param name="compatibleEqualVersion">Optional pure equality policy; false rejects a colliding queued/inflight version before copying.</param>
    /// <param name="rejectOlder">Reject rather than silently ignore older versions when a comparison is supplied.</param>
    /// <param name="isOutage">이 오류는 저장소 장애(예: 서킷 열림)라서 시도 횟수에 세지 않고 버리지도 않는다는 판정. 묶음이 이런 오류로 실패하면 건별로 나누지 않고 통째로 되돌리고, 건별 저장 중에 나면 남은 건을 되돌리고 멈춘다. null 이면 모든 실패를 센다.</param>
    /// <param name="maxPending">아직 내려 쓰지 못한 키 수의 상한. 기본은 제한 없음.</param>
    public WriteBehindWorker(string name, Action<IReadOnlyList<KeyValuePair<TKey, TValue>>, CancellationToken> saveBatch, Action<TKey, TValue, CancellationToken> saveOne,
        int flushIntervalMs = 1000, int batchSize = 100, int maxAttempts = 5, int shutdownTimeoutMs = 10000, int retryBackoffMs = 1000, int maxBackoffMs = 30000, Func<Exception, bool>? isOutage = null, Comparison<TValue>? compareVersion = null, int maxPending = int.MaxValue, Func<TValue, TValue, bool>? compatibleEqualVersion = null, bool rejectOlder = false)
    {
        if (maxPending < 1) throw new ArgumentOutOfRangeException(nameof(maxPending));
        _maxPending = maxPending;
        _isOutage = isOutage;
        _compareVersion = compareVersion;
        _compatibleEqualVersion = compatibleEqualVersion;
        _rejectOlder = rejectOlder;
        _queue = new WriteBehindQueue<TKey, TValue>();
        _name = name;
        _saveBatch = saveBatch ?? throw new ArgumentNullException(nameof(saveBatch));
        _saveOne = saveOne ?? throw new ArgumentNullException(nameof(saveOne));
        _flushIntervalMs = Math.Max(10, flushIntervalMs);
        _batchSize = Math.Max(1, batchSize);
        _maxAttempts = Math.Max(1, maxAttempts);
        _shutdownTimeoutMs = Math.Max(0, shutdownTimeoutMs);
        _pollMs = Math.Clamp(_flushIntervalMs / 4, 10, 250);
        int baseMs = Math.Max(1, retryBackoffMs);
        _backoff = new BackoffState(baseMs, Math.Max(baseMs, maxBackoffMs));
        _worker = new Thread(WorkerLoop) { Name = name + "Writer", IsBackground = true };
        _worker.Start();
    }

    /// <summary>아직 내려 쓰지 못한 키 수(대기 + 저장 중).</summary>
    public int Pending
    {
        get
        {
            lock (_lock)
            {
                int n = _queue.Count;
                foreach (TKey k in _inflight.Keys)
                    if (!_queue.TryGet(k, out _))
                        ++n;
                return n;
            }
        }
    }

    public bool IsStopped => !_worker.IsAlive;
    public bool HasDataLoss => Dropped != 0;
    public bool IsFullySaved => IsStopped && Pending == 0 && !HasDataLoss;

    public long Saved => Interlocked.Read(ref _saved);
    public long FailedBatches => Interlocked.Read(ref _failedBatches);
    public long Dropped => Interlocked.Read(ref _dropped);
    /// <summary>maxPending 에 걸려 받지 않은 Enqueue 수.</summary>
    public long Rejected => Interlocked.Read(ref _rejected);
    /// <summary>가장 최근 한 번 내려 쓰는 데 걸린 시간(ms)과 지금까지의 최대.</summary>
    public long LastFlushMs => Interlocked.Read(ref _lastFlushMs);
    public long MaxFlushMs => Interlocked.Read(ref _maxFlushMs);

    /// <summary>값을 저장 대기열에 넣는다(바로 돌아온다). 같은 키의 앞선 대기는 이 값으로 대체된다. 종료 중이거나, 새 키인데 maxPending 에 닿았으면 false.</summary>
    public bool Enqueue(TKey key, TValue value) => EnqueueCore(key, value, null);

    /// <summary>
    /// Checks capacity and version before copying a mutable input. The snapshot factory
    /// must produce an independent value with the same version; it runs under the worker
    /// lock and must not reenter the worker, block or acquire another lock.
    /// The caller must keep the input stable until this method returns.
    /// </summary>
    public bool EnqueueSnapshot(TKey key, TValue value, Func<TValue, TValue> snapshotFactory)
    {
        ArgumentNullException.ThrowIfNull(snapshotFactory);
        return EnqueueCore(key, value, snapshotFactory);
    }

    private bool EnqueueCore(TKey key, TValue value, Func<TValue, TValue>? snapshotFactory)
    {
        lock (_lock)
        {
            if (_stopping)
                return false;
            if (_compareVersion != null)
            {
                if (_queue.TryGet(key, out TValue queued))
                {
                    int cmp = _compareVersion(value, queued);
                    if (cmp < 0 && !_rejectOlder) return true;
                    if (cmp < 0 || (cmp == 0 && _compatibleEqualVersion != null && !_compatibleEqualVersion(value, queued)))
                    {
                        Interlocked.Increment(ref _versionRejected);
                        return false;
                    }
                }
                if (_inflight.TryGetValue(key, out var active))
                {
                    int cmp = _compareVersion(value, active);
                    if (cmp < 0 && !_rejectOlder) return true;
                    if (cmp < 0 || (cmp == 0 && _compatibleEqualVersion != null && !_compatibleEqualVersion(value, active)))
                    {
                        Interlocked.Increment(ref _versionRejected);
                        return false;
                    }
                }
            }
            // 합계가 상한에 닿았을 때만 정확한 키 수(Pending: 양쪽에 있는 키는 한 번)를 센다.
            if (_queue.Count + (long)_inflight.Count >= _maxPending && !_queue.TryGet(key, out _) && !_inflight.ContainsKey(key) && Pending >= _maxPending)
            {
                Interlocked.Increment(ref _rejected);
                return false;
            }
            // No snapshot is allocated for rejected or superseded requests.
            TValue snapshot = snapshotFactory == null ? value : snapshotFactory(value);
            _queue.Enqueue(key, snapshot, TimeUtil.MonotonicNowMillis());
            _attempts.Remove(key);
            return true;
        }
    }

    /// <summary>아직 저장소에 내려가지 않은 최신 값을 돌려준다(대기 중인 값이 저장 중인 값보다 새롭다). 없으면 false.</summary>
    public bool TryGetPending(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (_queue.TryGet(key, out value))
                return true;
            return _inflight.TryGetValue(key, out value!);
        }
    }

    /// <summary>
    /// 이 키가 대기와 저장 중 목록에서 빠질 때까지 기다린다. 이 키의 값을 버렸고 그 뒤의 값도 저장되지 않았으면 false(다른 키의 폐기는 상관없다).
    /// 생산자는 호출자가 막아야 한다. 조건부 DB 쓰기가 반영됐는지는 보장하지 않는다.
    /// </summary>
    public bool FlushKeyWithoutLoss(TKey key, int timeoutMs)
    {
        if (Thread.CurrentThread == _worker) throw new InvalidOperationException("Cannot flush from the writer thread.");
        if (timeoutMs < 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        long end = TimeUtil.MonotonicNowMillis() + timeoutMs;
        lock (_lock)
        {
            ++_flushWaiters;
            try
            {
                while (_queue.TryGet(key, out _) || _inflight.ContainsKey(key))
                {
                    if (!_worker.IsAlive) return false;
                    long left = end - TimeUtil.MonotonicNowMillis();
                    if (left <= 0) return false;
                    _flushNow = true;
                    Monitor.PulseAll(_lock);
                    Monitor.Wait(_lock, (int)Math.Min(left, 50));
                }
                return !_lostKeys.Contains(key);
            }
            finally { --_flushWaiters; }
        }
    }

    /// <summary>대기 중인 것을 모두 내려 쓸 때까지(또는 제한 시간까지) 기다린다. 다 내려 썼으면 true.</summary>
    public bool Flush(int timeoutMs)
    {
        if (Thread.CurrentThread == _worker) throw new InvalidOperationException("Cannot flush from the writer thread.");
        long end = TimeUtil.MonotonicNowMillis() + timeoutMs;
        lock (_lock)
        {
            _flushNow = true;
            ++_flushWaiters;
            try
            {
                Monitor.PulseAll(_lock);
                while (_queue.Count != 0 || _inflight.Count != 0)
                {
                    if (!_worker.IsAlive)
                        return false;               // 남은 것을 저장할 스레드가 없다
                    long left = end - TimeUtil.MonotonicNowMillis();
                    if (left <= 0)
                        return false;
                    Monitor.Wait(_lock, (int)Math.Min(left, 50));
                }
                return true;
            }
            finally { --_flushWaiters; }
        }
    }

    /// <summary>Flush succeeds only if the queue drains and no item has ever been dropped.</summary>
    public bool FlushWithoutLoss(int timeoutMs) => Flush(timeoutMs) && !HasDataLoss;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_stopping)
                return;
            _stopping = true;                   // 이후 Enqueue 는 무시한다. 남은 것은 워커가 비운다
            _nextProbeMs = 0;                   // 백오프 중이어도 바로 한 번 확인 저장을 한다
            Monitor.PulseAll(_lock);
        }
        if (Thread.CurrentThread == _worker)
        {
            StartShutdownThread(FinishShutdown);
            return;
        }
        FinishShutdown();
    }

    private void StartShutdownThread(ThreadStart action)
    {
        new Thread(action) { IsBackground = true, Name = _name + "Shutdown" }.Start();
    }

    private void FinishShutdown()
    {
        if (!_worker.Join(_shutdownTimeoutMs))
        {
            try { _cts.Cancel(); }
            catch (AggregateException e) { LogManager.Error("[{0}] cancellation failed: {1}", _name, e); }
            bool stopped = _worker.Join(1000);
            LogManager.Error("[{0}] shutdown timed out. unsaved={1}", _name, Pending);
            if (!stopped)
            {
                StartShutdownThread(() => { _worker.Join(); _cts.Dispose(); });
                return;
            }
        }
        _cts.Dispose();
    }

    private void WorkerLoop()
    {
        List<KeyValuePair<TKey, TValue>> batch = new List<KeyValuePair<TKey, TValue>>();
        while (true)
        {
            batch.Clear();
            bool probe = false;
            lock (_lock)
            {
                while (true)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        _flushNow = false;
                        Monitor.PulseAll(_lock);                // Dispose 가 제한 시간을 넘겨 취소했다: 저장소가 죽어 있어도 스레드가 남지 않게 끝낸다
                        return;
                    }
                    if (_queue.Count == 0)
                    {
                        _flushNow = false;
                        Monitor.PulseAll(_lock);                // Flush 대기자를 깨운다
                        if (_stopping)
                            return;
                        Monitor.Wait(_lock, _pollMs);           // 새 키는 Enqueue 가 깨우지 않는다(모아 쓰려고). 주기적으로 확인한다
                        continue;
                    }

                    long now = TimeUtil.MonotonicNowMillis();
                    bool force = _stopping || _flushNow;        // 종료나 Flush 요청이면 묵지 않았어도 바로 쓴다
                    probe = false;
                    if (_backoff.ShouldSkip(now))
                    {
                        // 백오프 중에는 종료/Flush 대기가 있을 때만, 정해진 간격으로 확인 저장을 한다
                        if (!(_stopping || _flushWaiters > 0) || now < _nextProbeMs)
                        {
                            Monitor.Wait(_lock, (int)Math.Clamp(_backoff.NextRetryMs - now, 1, _pollMs));
                            continue;
                        }
                        probe = true;
                        _nextProbeMs = now + ProbeIntervalMs;
                    }

                    int n = force ? _queue.DrainAll(batch, _batchSize) : _queue.Drain(batch, now, _flushIntervalMs, _batchSize);
                    if (n > 0)
                    {
                        foreach (KeyValuePair<TKey, TValue> kv in batch)
                            _inflight[kv.Key] = kv.Value;
                        break;
                    }
                    Monitor.Wait(_lock, _pollMs);
                }
            }

            long t0 = TimeUtil.MonotonicNowMillis();
            bool storeOk = Save(batch, probe);
            long ms = TimeUtil.MonotonicNowMillis() - t0;
            Interlocked.Exchange(ref _lastFlushMs, ms);
            if (ms > Interlocked.Read(ref _maxFlushMs))
                Interlocked.Exchange(ref _maxFlushMs, ms);
            if (storeOk)
                _backoff.Reset();
            else if (!probe)
                _backoff.OnFail(TimeUtil.MonotonicNowMillis());
        }
    }

    /// <summary>한 묶음을 저장한다. 묶음이 실패하면 한 건씩 나눠 시도한다. 저장소가 살아 있으면(묶음 성공 또는 건별로 하나라도 성공) true.</summary>
    private bool Save(List<KeyValuePair<TKey, TValue>> batch, bool probe)
    {
        try
        {
            _saveBatch(batch, _cts.Token);
            Complete(batch, 0, batch.Count, null, probe);
            return true;
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failedBatches);
            LogManager.Warning("[{0}] batch save failed ({1} items): {2}", _name, batch.Count, e.Message);
            if (probe || IsOutage(e))
            {
                Complete(batch, 0, batch.Count, e, probe);       // 저장소 장애나 확인 저장 실패: 건별로 나눠 두드리지 않고 통째로 되돌린다
                return false;
            }
        }

        // 건별 저장에서 하나라도 성공했으면 저장소는 살아 있다: 실패한 건(포이즌 필릿 등)은 자체 재시도/폐기로 다루고
        // 워커 전체 백오프는 걸지 않는다. 전부 실패했을 때만 저장소 문제로 보고 백오프한다.
        int ok = 0;
        for (int i = 0; i < batch.Count; ++i)
        {
            if (_cts.IsCancellationRequested)
            {
                Complete(batch, i, batch.Count - i, new OperationCanceledException(), probe);
                break;
            }
            try
            {
                _saveOne(batch[i].Key, batch[i].Value, _cts.Token);
                Complete(batch, i, 1, null, probe);
                ++ok;
            }
            catch (Exception e)
            {
                if (IsOutage(e))
                {
                    Complete(batch, i, batch.Count - i, e, probe);   // 건별 저장 중에 장애: 남은 건은 두드리지 않고 되돌린 뒤 백오프한다
                    return false;
                }
                Complete(batch, i, 1, e, probe);
            }
        }
        return ok > 0;
    }

    // 판정 콜백의 예외가 워커 스레드를 벗어나면 프로세스가 끝난다. 판정하지 못하면 장애가 아닌 실패로 다룬다(콜백이 없을 때와 같다).
    private bool IsOutage(Exception error)
    {
        if (_isOutage == null) return false;
        try { return _isOutage(error); }
        catch (Exception e)
        {
            LogManager.Error("[{0}] isOutage callback failed: {1}", _name, e);
            return false;
        }
    }

    /// <summary>저장이 끝난 항목을 저장 중 목록에서 뺀다. 성공이면 끝. 실패면 시도 횟수를 올리고, 한도를 넘으면 버리고 아니면 큐로 되돌린다
    /// (그사이 같은 키의 더 새 값이 들어왔으면 되돌린 값은 버려진다).</summary>
    private void Complete(List<KeyValuePair<TKey, TValue>> batch, int start, int count, Exception? error, bool probe)
    {
        lock (_lock)
        {
            for (int i = start; i < start + count; ++i)
            {
                TKey key = batch[i].Key;
                _inflight.Remove(key);
                if (error == null)
                {
                    Interlocked.Increment(ref _saved);
                    _attempts.Remove(key);
                    _lostKeys.Remove(key);
                    continue;
                }

                // A newer snapshot supersedes this failed write; do not charge its retry budget.
                if (_queue.TryGet(key, out _)) continue;

                if (probe || _cts.IsCancellationRequested || IsOutage(error))
                {
                    _queue.Requeue(key, batch[i].Value, TimeUtil.MonotonicNowMillis());       // 시도 횟수에 세지 않는다: 저장소가 돌아오면 저장한다
                    continue;
                }

                _attempts.TryGetValue(key, out int tries);
                if (++tries >= _maxAttempts)
                {
                    _attempts.Remove(key);
                    _lostKeys.Add(key);
                    Interlocked.Increment(ref _dropped);
                    LogManager.Error("[{0}] dropped after {1} failed attempts. key={2}: {3}", _name, tries, key, error.Message);
                }
                else
                {
                    _attempts[key] = tries;
                    _queue.Requeue(key, batch[i].Value, TimeUtil.MonotonicNowMillis());
                    LogManager.Warning("[{0}] save failed, will retry. key={1}, attempt={2}: {3}", _name, key, tries, error.Message);
                }
            }
            Monitor.PulseAll(_lock);
        }
    }
}
