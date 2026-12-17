using System;
using System.Collections.Generic;
using System.Diagnostics;
using Core.Graphics.Chunked;

namespace Core.Gfx.ChunkTextures;

// Render-thread only. Queue stores keys, not CPU leases. Caller owns cache and frame.
public sealed class ChunkUploadQueue
{
    private readonly ChunkGpuCache _cache;
    private Queue<ChunkKey> _pending = new();
    private Queue<ChunkKey> _prefetch = new();
    private HashSet<ChunkKey> _keys = new();
    public long Generation { get; private set; }
    public int VisiblePending => _pending.Count;
    public int PrefetchPending => _prefetch.Count;
    private readonly int _capacity;
    private long _frames, _checks, _ready, _attempts, _bytes, _failures, _byteStops, _countStops, _timeStops;
    private double _milliseconds;
    public ChunkUploadDiagnostics GetDiagnostics() => new(
        _frames, _checks, _ready, _attempts, _bytes, _failures,
        _byteStops, _countStops, _timeStops, _milliseconds,
        VisiblePending, PrefetchPending, Generation);
    public ChunkUploadQueue(ChunkGpuCache cache, int capacity = 4096)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }
    public int Count => _pending.Count + _prefetch.Count;
    public bool Enqueue(ChunkKey key)
    {
        if (_keys.Contains(key))
        {
            // Legacy Enqueue is a visible request; promote an existing prefetch.
            if (_prefetch.Contains(key))
            {
                int n = _prefetch.Count;
                while (n-- > 0)
                {
                    var old = _prefetch.Dequeue();
                    if (!EqualityComparer<ChunkKey>.Default.Equals(old, key)) _prefetch.Enqueue(old);
                }
                _cache.CancelPartialUnless(k => _pending.Contains(k) || k.Equals(key));
                _pending.Enqueue(key);
            }
            return true;
        }
        if (Count >= _capacity) return false;
        _cache.CancelPartialUnless(k => _pending.Contains(k) || k.Equals(key));
        _keys.Add(key);
        _pending.Enqueue(key);
        return true;
    }
    // Input order is priority order (caller may sort by camera distance).
    // Replace the entire desired set, visible first, with bounded capacity.
    public long RequestGeneration(IEnumerable<ChunkKey> visible, IEnumerable<ChunkKey> prefetch)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(prefetch);
        var next = checked(Generation + 1);
        var v = new Queue<ChunkKey>();
        var p = new Queue<ChunkKey>();
        var keys = new HashSet<ChunkKey>();
        void Add(IEnumerable<ChunkKey> source, Queue<ChunkKey> target)
        {
            foreach (var key in source)
            {
                if (keys.Count >= _capacity) break;
                if (keys.Add(key)) target.Enqueue(key);
            }
        }
        Add(visible, v);
        Add(prefetch, p);
        _cache.CancelPartialUnless(key => v.Count > 0 ? v.Contains(key) : keys.Contains(key));
        _pending = v; _prefetch = p; _keys = keys;
        return Generation = next;
    }

    public void Clear()
    {
        var next = checked(Generation + 1);
        _cache.CancelPartialUnless(static _ => false);
        _pending.Clear(); _prefetch.Clear(); _keys.Clear();
        Generation = next;
    }

    // Call once per open cache frame. Failed/missing requests rotate to next frame.
    // Limits cover upload attempts, including failures; time is a soft boundary.
    public ChunkUploadFrameResult Pump(ChunkUploadBudget budget)
    {
        if (budget.MaxBytes < 0 || budget.MaxUploads < 0 ||
            !double.IsFinite(budget.MaxMilliseconds) || budget.MaxMilliseconds < 0 ||
            budget.MaxChecks < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        long start = Stopwatch.GetTimestamp(), bytes = 0;
        int attempts = 0, ready = 0, checkedCount = 0;
        double Elapsed() => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        void Drain(Queue<ChunkKey> queue, int limit)
        {
            int count = Math.Min(queue.Count, limit);
            for (int i = 0; i < count && checkedCount < budget.MaxChecks &&
                Elapsed() < budget.MaxMilliseconds; i++)
            {
                var key = queue.Peek();
                checkedCount++;
                bool ok = _cache.TryGetOrUploadCore(key, n =>
                {
                    if (attempts >= budget.MaxUploads) { _countStops++; return false; }
                    if (n > budget.MaxBytes - bytes) { _byteStops++; return false; }
                    if (Elapsed() >= budget.MaxMilliseconds) { _timeStops++; return false; }
                    attempts++;
                    bytes += n;
                    return true;
                }, out _, (remaining, rowBytes) =>
                {
                    if (attempts >= budget.MaxUploads) { _countStops++; return 0; }
                    if (Elapsed() >= budget.MaxMilliseconds) { _timeStops++; return 0; }
                    long n = Math.Min(remaining, budget.MaxBytes - bytes);
                    n -= n % rowBytes;
                    if (n == 0) { _byteStops++; return 0; }
                    attempts++;
                    bytes += n;
                    return n;
                });
                queue.Dequeue();
                if (ok) { _keys.Remove(key); ready++; }
                else queue.Enqueue(key);
            }
        }
        try
        {
        Drain(_pending, budget.MaxChecks);
        // Strict visible-first: unresolved visible requests reserve all remaining budget.
        if (_pending.Count == 0)
            Drain(_prefetch, budget.MaxChecks - checkedCount);
        return new(checkedCount, ready, attempts, bytes, Elapsed(), Count);
        }
        catch { _failures++; throw; }
        finally
        {
            _frames++; _checks += checkedCount; _ready += ready;
            _attempts += attempts; _bytes += bytes; _milliseconds += Elapsed();
        }
    }
}

public readonly record struct ChunkUploadBudget(long MaxBytes, int MaxUploads,
    double MaxMilliseconds, int MaxChecks = 128)
{
    public static ChunkUploadBudget Default => new(4L * 1024 * 1024, 2, 2);
}
public readonly record struct ChunkUploadFrameResult(int Checked, int Ready,
    int Attempts, long ReservedBytes, double ElapsedMilliseconds, int Pending);

 // Lifetime counters; reserved bytes include failed or rejected device attempts.
public readonly record struct ChunkUploadDiagnostics(long Pumps, long Checked,
    long Ready, long Attempts, long ReservedBytes, long FailedPumps,
    long ByteGateRejections, long CountGateRejections, long TimeGateRejections,
    double PumpMilliseconds, int VisiblePending, int PrefetchPending, long Generation);
