#nullable enable annotations
using System;
using System.Collections.Generic;
using Core.Graphics.Chunked;

namespace Core.Gfx.ChunkTextures
{
    // One source/view, render thread only. Pool and CPU cache are externally owned.
    public sealed class ChunkGpuCache : IDisposable
    {
        private readonly ChunkTexturePool _pool;
        private readonly ChunkCache _cpu;
        private readonly Dictionary<ChunkKey, LinkedListNode<Entry>> _map = new();
        private readonly LinkedList<Entry> _lru = new();
        private HashSet<ChunkKey> _visible = new();
        private readonly HashSet<ChunkKey> _submitted = new();
        private bool _frame, _disposed;
        private long _hits, _misses, _cpuMisses, _budgetRejects, _uploads, _uploadBytes,
            _uploadTicks, _uploadFailures, _evictions, _revisions, _invalidations, _deferred;
        public ChunkGpuSnapshot GetDiagnostics()
        {
            Verify();
            int protectedCount = 0;
            long protectedBytes = 0;
            foreach (var node in _lru)
                if (Protected(node.Key)) { protectedCount++; protectedBytes += node.Bytes; }
            return new ChunkGpuSnapshot(_hits, _misses, _cpuMisses, _budgetRejects,
                _uploads, _uploadBytes, _uploadTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                _uploadFailures, _evictions, _revisions, _invalidations, _deferred,
                _map.Count, protectedCount, protectedBytes, _invalid.Count);
        }
        private sealed record Partial(ChunkKey Key, ChunkTexturePool.Lease Lease, long Revision, int Rows);
        private Partial? _partial;
        internal void CancelPartialUnless(Func<ChunkKey, bool> keep)
        {
            Verify();
            if (_partial is { } p && !keep(p.Key))
            {
                _pool.Discard(p.Lease);
                _partial = null;
            }
        }
        public (ChunkKey Key, int UploadedRows, int TotalRows)? GetPartialProgress()
        {
            Verify();
            return _partial is { } p ? (p.Key, p.Rows, p.Lease.Height) : null;
        }
        private readonly HashSet<ChunkKey> _invalid = new();
        private sealed record Entry(ChunkKey Key, ChunkTexturePool.Lease Lease, long Bytes, long Revision);

        public ChunkGpuCache(ChunkTexturePool pool, ChunkCache cpu)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            _cpu = cpu ?? throw new ArgumentNullException(nameof(cpu));
            _pool.Verify();
        }

        private void Verify()
        {
            _pool.Verify();
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        public int Count { get { Verify(); return _map.Count; } }

        public void BeginFrame(IEnumerable<ChunkKey> visible)
        {
            Verify();
            if (_frame) throw new InvalidOperationException("Frame already open.");
            DrainInvalidations();
            _visible = new HashSet<ChunkKey>(visible);
            _submitted.Clear();
            _frame = true;
        }

        // Call only after all draws using returned IDs have been submitted.
        public void EndFrame()
        {
            Verify();
            if (!_frame) throw new InvalidOperationException("No open frame.");
            _submitted.Clear();
            _frame = false;
            DrainInvalidations();
        }

        private bool Protected(ChunkKey key) => _visible.Contains(key) || _submitted.Contains(key);

        public bool TryGetOrUpload(ChunkKey key, out uint textureId)
            => TryGetOrUploadCore(key, null, out textureId);

        public bool TryGetResident(ChunkKey key, out uint textureId)
            => TryGetOrUploadCore(key, static _ => false, out textureId);

        // Gate is evaluated against the exact CPU lease before eviction or upload.
        internal bool TryGetOrUploadCore(ChunkKey key, Func<long, bool>? admit, out uint textureId, Func<long, int, long>? slice = null)
        {
            Verify();
            if (!_frame) throw new InvalidOperationException("BeginFrame required.");
            textureId = 0;
            using var cpu = _cpu.Acquire(key);
            if (_invalid.Contains(key)) { _deferred++; return false; }
            if (_map.TryGetValue(key, out var hit))
            {
                if (cpu != null && cpu.ContentRevision != hit.Value.Revision)
                {
                    _revisions++;
                    if (_submitted.Contains(key)) { _invalid.Add(key); _deferred++; return false; }
                    Remove(hit);
                }
                else
                {
                    _hits++;
                    _submitted.Add(key);
                    _lru.Remove(hit);
                    _lru.AddFirst(hit);
                    textureId = hit.Value.Lease.TextureId;
                    return true;
                }
            }

            _misses++;
            if (cpu == null) { if (_partial is { } p && p.Key.Equals(key)) CancelPartialUnless(static _ => false); _cpuMisses++; return false; }
            long bytes = cpu.ByteLength;
            if (slice != null && _pool.SupportsRows)
            {
                if (_partial is { } old && old.Key.Equals(key) && old.Revision != cpu.ContentRevision)
                    CancelPartialUnless(static _ => false);
                if (_partial is { } other && !other.Key.Equals(key)) return false;
                int done = _partial?.Rows ?? 0;
                int rowBytes = checked(cpu.Width * 4);
                long allowed = slice((long)(cpu.Height - done) * rowBytes, rowBytes);
                if (allowed == 0) return false;
                int rows = checked((int)(allowed / rowBytes));
                if (_partial != null)
                    return ContinuePartial(key, cpu, rows, out textureId);
                if (rows < cpu.Height)
                {
                    if (!EnsureSpace(bytes)) return false;
                    _partial = new Partial(key, _pool.Reserve(cpu.Width, cpu.Height), cpu.ContentRevision, 0);
                    return ContinuePartial(key, cpu, rows, out textureId);
                }
            }
            else
            {
                if (admit != null && !admit(bytes)) return false;
                if (_partial is { } p && p.Key.Equals(key)) CancelPartialUnless(static _ => false);
            }
            if (!EnsureSpace(bytes)) return false;

            _map.EnsureCapacity(_map.Count + 1);
            _submitted.EnsureCapacity(_submitted.Count + 1);
            ChunkTexturePool.Lease lease;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { lease = _pool.Rent(cpu.Width, cpu.Height, cpu.Memory); }
            catch { _uploadFailures++; throw; }
            finally { _uploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start; }
            _uploads++;
            _uploadBytes += bytes;
            try
            {
                var node = new LinkedListNode<Entry>(new Entry(key, lease, bytes, cpu.ContentRevision));
                textureId = lease.TextureId;
                _map.Add(key, node);
                _lru.AddFirst(node);
                _submitted.Add(key);
                return true;
            }
            catch
            {
                if (_map.TryGetValue(key, out var registered))
                {
                    if (registered.List != null) _lru.Remove(registered);
                    _map.Remove(key);
                }
                _submitted.Remove(key);
                lease.Dispose();
                textureId = 0;
                throw;
            }
        }

        internal ChunkGpuCache[] Peers { get; set; } = Array.Empty<ChunkGpuCache>();

        // Non-pinning probe; caller must protect and revalidate before drawing.
        public bool IsResident(ChunkKey key)
        {
            Verify();
            if (_invalid.Contains(key) || !_map.TryGetValue(key, out var node)) return false;
            using var cpu = _cpu.Acquire(key);
            return cpu == null || cpu.ContentRevision == node.Value.Revision;
        }

        private long Reclaimable()
        {
            long bytes = 0;
            foreach (var e in _lru)
                if (!Protected(e.Key)) bytes += e.Bytes;
            return bytes;
        }

        private void Reclaim(ref long needed)
        {
            for (var n = _lru.Last; n != null && needed > 0;)
            {
                var prev = n.Previous;
                if (!Protected(n.Value.Key))
                {
                    needed -= n.Value.Bytes;
                    Remove(n);
                    _evictions++;
                }
                n = prev;
            }
        }

        private bool EnsureSpace(long bytes)
        {
            var s = _pool.GetMemorySnapshot();
            long needed = bytes - (s.BudgetBytes - s.ActiveBytes - s.QuarantineBytes);
            if (needed > 0)
            {
                long reclaim = Reclaimable();
                foreach (var peer in Peers)
                    if (peer != this) reclaim += peer.Reclaimable();
                if (reclaim < needed) { _budgetRejects++; return false; }
                Reclaim(ref needed);
                foreach (var peer in Peers)
                    if (peer != this && needed > 0) peer.Reclaim(ref needed);
            }

            return true;
        }

        private bool ContinuePartial(ChunkKey key, ChunkLease cpu, int rows, out uint textureId)
        {
            textureId = 0;
            var p = _partial!;
            int rowBytes = checked(cpu.Width * 4);
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _pool.UploadRows(p.Lease, p.Rows, rows, cpu.Memory.Slice(p.Rows * rowBytes, rows * rowBytes));
                int done = p.Rows + rows;
                if (done < cpu.Height)
                {
                    _partial = p with { Rows = done };
                    return false;
                }
                _map.EnsureCapacity(_map.Count + 1);
                _submitted.EnsureCapacity(_submitted.Count + 1);
                var node = new LinkedListNode<Entry>(new Entry(key, p.Lease, cpu.ByteLength, cpu.ContentRevision));
                textureId = p.Lease.TextureId;
                _map.Add(key, node);
                _lru.AddFirst(node);
                _submitted.Add(key);
                _partial = null;
                _uploads++;
                _uploadBytes += cpu.ByteLength;
                return true;
            }
            catch
            {
                _uploadFailures++;
                if (_map.TryGetValue(key, out var registered))
                {
                    if (registered.List != null) _lru.Remove(registered);
                    _map.Remove(key);
                }
                _submitted.Remove(key);
                textureId = 0;
                CancelPartialUnless(static _ => false);
                throw;
            }
            finally { _uploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start; }
        }

        private void Remove(LinkedListNode<Entry> node)
        {
            node.Value.Lease.Dispose(); // keep ownership if return fails
            _map.Remove(node.Value.Key);
            _lru.Remove(node);
        }

        // Publish CPU edits/invalidate loader first, then call on render thread.
        public bool Invalidate(ChunkKey key)
        {
            Verify();
            bool partial = _partial is { } p && p.Key.Equals(key);
            if (partial) CancelPartialUnless(static _ => false);
            if (!_map.TryGetValue(key, out var node)) return partial;
            _invalidations++;
            _invalid.Add(key);
            if (!_frame || !_submitted.Contains(key))
            {
                Remove(node);
                _invalid.Remove(key);
            }
            return true;
        }

        private void DrainInvalidations()
        {
            foreach (var key in _invalid)
                if (_map.TryGetValue(key, out var node)) Remove(node);
            _invalid.Clear();
        }

        public void Clear()
        {
            Verify();
            if (_frame) throw new InvalidOperationException("EndFrame required.");
            CancelPartialUnless(static _ => false);
            while (_lru.Last != null) Remove(_lru.Last);
            _invalid.Clear();
            _visible.Clear();
        }

        // Only after the owning GL context has been permanently destroyed.
        public void AbandonDestroyedContext()
        {
            _pool.VerifyOwnerThread();
            if (!_pool.IsAbandoned) throw new InvalidOperationException("Abandon pool first.");
            _partial = null;
            _map.Clear(); _lru.Clear(); _invalid.Clear(); _visible.Clear(); _submitted.Clear();
            _frame = false; _disposed = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            Verify();
            if (_frame) throw new InvalidOperationException("EndFrame required.");
            CancelPartialUnless(static _ => false);
            while (_lru.Last != null) Remove(_lru.Last);
            _disposed = true;
        }
    }
}
