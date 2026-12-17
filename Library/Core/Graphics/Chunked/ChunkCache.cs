using System.Diagnostics.CodeAnalysis;

namespace Core.Graphics.Chunked;

/// <summary>바이트 예산 기반 LRU 캐시. 스레드 세이프.</summary>
public sealed class ChunkCache : IDisposable
{
    private readonly record struct Entry(ChunkKey Key, ChunkBuffer Buffer);

    private readonly object _gate = new();
    private readonly Dictionary<ChunkKey, LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly long _budgetBytes;
    private long _bytes;
    private long _logicalBytes;
    private HashSet<ChunkKey> _visible = new();
    private long _protectionRejections;
    private long _budgetEvictions;
    private bool _disposed;
    private long _hits, _misses, _admissions, _rejections;
    private long _replacements, _duplicateAdmissions, _invalidations;
    private long _oversizedRejections, _disposedRejections, _peakBytes;

    private static void Increment(ref long value)
    {
        if (value < long.MaxValue) value++;
    }

    /// <summary>Consistent per-cache snapshot. Contains probes are not counted as reads.</summary>
    public ChunkCacheDiagnostics GetDiagnostics()
    {
        lock (_gate)
        {
            var protection = GetProtectionSnapshot();
            return new(_budgetBytes, _bytes, _logicalBytes, _peakBytes,
                _map.Count, _disposed, _hits, _misses, _admissions,
                _rejections, _replacements, _duplicateAdmissions,
                _invalidations, _oversizedRejections, _disposedRejections,
                protection.VisibleKeys, protection.ResidentProtected,
                protection.ProtectedBytes, _protectionRejections, _budgetEvictions);
        }
    }

    public bool IsDisposed { get { lock (_gate) return _disposed; } }

    /// <summary>Replace the visible set for this cache (one view/source).
    /// Missing visible keys are protected when subsequently admitted.</summary>
    public void SetVisibleChunks(IEnumerable<ChunkKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        lock (_gate)
            if (_disposed) return;

        // Enumerate caller code outside the cache lock.
        var snapshot = new HashSet<ChunkKey>(keys);
        lock (_gate)
        {
            if (!_disposed) _visible = snapshot;
        }
    }

    public (int VisibleKeys, int ResidentProtected, long ProtectedBytes,
        long ProtectionRejections, long BudgetEvictions) GetProtectionSnapshot()
    {
        lock (_gate)
        {
            int count = 0;
            long bytes = 0;
            foreach (var entry in _lru)
            {
                if (!_visible.Contains(entry.Key)) continue;
                count++;
                bytes += entry.Buffer.RentedByteLength;
            }
            return (_visible.Count, count, bytes, _protectionRejections, _budgetEvictions);
        }
    }

    public ChunkCache(long budgetBytes)
    {
        if (budgetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(budgetBytes));
        _budgetBytes = budgetBytes;
    }

    public long BudgetBytes => _budgetBytes;
    public long LogicalBytes { get { lock (_gate) return _logicalBytes; } }
    public long AvailableBytes { get { lock (_gate) return _budgetBytes - _bytes; } }

    public (long BudgetBytes, long RentedBytes, long LogicalBytes, int Count) GetMemorySnapshot()
    {
        lock (_gate) return (_budgetBytes, _bytes, _logicalBytes, _map.Count);
    }

    /// <summary>Actual rented array capacity charged per cache entry.</summary>
    public long UsedBytes { get { lock (_gate) return _bytes; } }
    public int Count { get { lock (_gate) return _map.Count; } }

    public bool Contains(ChunkKey key)
    {
        lock (_gate) return !_disposed && _map.ContainsKey(key);
    }

    /// <summary>성공 시 참조가 1 증가한 버퍼를 반환. 사용 후 buffer.Release() 필수.</summary>
    public bool TryGet(ChunkKey key, [NotNullWhen(true)] out ChunkBuffer? buffer)
    {
        lock (_gate)
        {
            if (!_disposed && _map.TryGetValue(key, out var node) && node.Value.Buffer.TryAddRef())
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                buffer = node.Value.Buffer;
                Increment(ref _hits);
                return true;
            }
            Increment(ref _misses);
        }
        buffer = null;
        return false;
    }

    /// <summary>Returns an independent disposable reference, or null on cache miss.</summary>
    public ChunkLease? Acquire(ChunkKey key)
    {
        if (!TryGet(key, out var buffer)) return null;
        try { return new ChunkLease(buffer); }
        catch { buffer.Release(); throw; }
    }

    /// <summary>호출자의 참조 1개를 캐시에 넘긴다(소유권 이전). 예산 초과 단일 청크는 즉시 해제.</summary>
    public void Add(ChunkKey key, ChunkBuffer buffer) => TryAddOwned(key, buffer);

    /// <summary>Consumes one owned reference on normal return, including rejection after disposal.</summary>
    public bool TryAddOwned(ChunkKey key, ChunkBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_gate)
        {
            if (_disposed || buffer.RentedByteLength > _budgetBytes)
            {
                buffer.Release();
                Increment(ref _rejections);
                if (_disposed) Increment(ref _disposedRejections);
                else Increment(ref _oversizedRejections);
                return false;
            }

            if (_map.TryGetValue(key, out var same) && ReferenceEquals(same.Value.Buffer, buffer))
            {
                _lru.Remove(same);
                _lru.AddFirst(same);
                buffer.Release(); // consume caller-owned extra reference
                Increment(ref _duplicateAdmissions);
                return true;
            }

            _map.TryGetValue(key, out var old);
            long retained = _bytes - (old?.Value.Buffer.RentedByteLength ?? 0);
            long limit = _budgetBytes - buffer.RentedByteLength;

            // Preflight before eviction: rejection must preserve existing entries.
            if (retained > limit)
            {
                long needed = retained - limit;
                for (var node = _lru.Last; node != null && needed > 0; node = node.Previous)
                {
                    if (ReferenceEquals(node, old) || _visible.Contains(node.Value.Key))
                        continue;
                    needed -= node.Value.Buffer.RentedByteLength;
                }
                if (needed > 0)
                {
                    if (_protectionRejections < long.MaxValue) _protectionRejections++;
                    buffer.Release();
                    Increment(ref _rejections);
                    return false;
                }
            }

            // Allocate bookkeeping before changing ownership or evicting entries.
            var incoming = new LinkedListNode<Entry>(new Entry(key, buffer));
            if (old == null)
                _map.EnsureCapacity(checked(_map.Count + 1));

            if (old != null)
                RemoveLocked(old);

            // Evict only unprotected entries, oldest first.
            var victim = _lru.Last;
            while (_bytes > limit && victim != null)
            {
                var previous = victim.Previous;
                if (!_visible.Contains(victim.Value.Key))
                {
                    RemoveLocked(victim);
                    if (_budgetEvictions < long.MaxValue) _budgetEvictions++;
                }
                victim = previous;
            }

            _map.Add(key, incoming);
            _lru.AddFirst(incoming);
            _bytes += buffer.RentedByteLength;
            _logicalBytes += buffer.ByteLength;
            _peakBytes = Math.Max(_peakBytes, _bytes);
            Increment(ref _admissions);
            if (old != null) Increment(ref _replacements);
            return true;
        }
    }

    private void RemoveLocked(LinkedListNode<Entry> node)
    {
        _map.Remove(node.Value.Key);
        _lru.Remove(node);
        _bytes -= node.Value.Buffer.RentedByteLength;
        _logicalBytes -= node.Value.Buffer.ByteLength;
        node.Value.Buffer.Release();
    }

    /// <summary>Invalidates a cached chunk.</summary>
    public bool Remove(ChunkKey key)
    {
        lock (_gate)
        {
            if (_disposed || !_map.TryGetValue(key, out var node)) return false;
            RemoveLocked(node);
            Increment(ref _invalidations);
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (!_disposed) ClearLocked();
        }
    }

    // Called only under _gate. Outstanding leases own independent references.
    private void ClearLocked()
    {
        while (_lru.Last is { } node)
            RemoveLocked(node);
        _visible.Clear();
    }

    /// <summary>Permanently closes admission. Existing leases remain valid.
    /// Stop and join the loader before disposing its cache/source.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ClearLocked();
        }
    }
}
