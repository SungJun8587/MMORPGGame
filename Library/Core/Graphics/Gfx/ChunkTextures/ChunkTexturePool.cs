using System;
using System.Collections.Generic;

namespace Core.Gfx.ChunkTextures
{
    // Exclusive leases; callers must finish submitting draws before returning a lease.
    public sealed class ChunkTexturePool : IDisposable
    {
        private readonly IChunkTextureDevice _device;
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private readonly List<Entry> _idle = new();
        private readonly HashSet<Entry> _live = new();
        private readonly int _maxIdle;
        private bool _disposed;
        public bool IsAbandoned { get; private set; }
        public Guid ContextGeneration { get; } = Guid.NewGuid();
        private long _budget, _activeBytes, _idleBytes, _peakBytes;
        private long _uploadCalls, _uploadFailures, _uploadedBytes, _uploadTicks;
        public ChunkTextureUploadSnapshot GetUploadDiagnostics()
        {
            Verify();
            return new ChunkTextureUploadSnapshot(_uploadCalls, _uploadFailures, _uploadedBytes,
                _uploadTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, _created, _reused);
        }
        private long _created, _deleted, _reused, _rejected, _evicted;
        // Failed cleanup remains accounted for and is never reused.
        private readonly List<Entry> _quarantine = new();
        private long _quarantineBytes;
        public const long DefaultBudgetBytes = 256L * 1024 * 1024;
        private long TotalBytes => _activeBytes + _idleBytes + _quarantineBytes;
        public ChunkTextureMemorySnapshot GetMemorySnapshot()
        {
            Verify();
            return new ChunkTextureMemorySnapshot(_budget, _activeBytes, _idleBytes,
                _quarantineBytes, _peakBytes, _live.Count, _idle.Count, _quarantine.Count,
                _created, _deleted, _reused, _rejected, _evicted);
        }
        public bool TrySetBudget(long bytes)
        {
            Verify();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
            if (_activeBytes + _quarantineBytes > bytes) return false;
            while (TotalBytes > bytes) EvictOldest();
            _budget = bytes;
            return true;
        }
        private void EvictOldest()
        {
            var e = _idle[0];
            _device.Delete(e.Id);
            _idle.RemoveAt(0);
            _idleBytes -= e.Bytes;
            _deleted++;
            _evicted++;
        }
        internal sealed class Entry
        {
            internal uint Id;
            internal int Width, Height;
            internal long Bytes => (long)Width * Height * 4;
        }
        public ChunkTexturePool(IChunkTextureDevice device, int maxIdle = 16) : this(device, maxIdle, DefaultBudgetBytes) { }
        public ChunkTexturePool(IChunkTextureDevice device, int maxIdle, long budgetBytes)
        {
            _device = device ?? throw new ArgumentNullException(nameof(device));
            if (maxIdle < 0) throw new ArgumentOutOfRangeException(nameof(maxIdle));
            _maxIdle = maxIdle;
            if (budgetBytes <= 0) throw new ArgumentOutOfRangeException(nameof(budgetBytes));
            _budget = budgetBytes;
            Verify();
        }
        internal void VerifyOwnerThread()
        {
            if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("Wrong render thread.");
        }
        internal void Verify()
        {
            VerifyOwnerThread();
            ObjectDisposedException.ThrowIf(IsAbandoned, this);
            _device.VerifyAccess();
        }
        public Lease Rent(int width, int height, ReadOnlyMemory<byte> rgba)
        {
            Verify();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
                throw new ArgumentException("Invalid RGBA8 dimensions.");
            var lease = Reserve(width, height);
            try { UploadRows(lease, 0, height, rgba); return lease; }
            catch { Discard(lease); throw; }
        }
        internal bool SupportsRows => _device is IChunkTextureRowDevice;
        internal Lease Reserve(int width, int height)
        {
            Verify();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException();
            long bytes = checked(width * height * 4);
            if (bytes > _budget - _activeBytes - _quarantineBytes)
            {
                _rejected++;
                throw new InvalidOperationException("GPU texture budget exhausted.");
            }
            // Reserve bookkeeping before device calls.
            _live.EnsureCapacity(_live.Count + 1);
            _quarantine.EnsureCapacity(_quarantine.Count + 1);
            int i = _idle.FindLastIndex(e => e.Width == width && e.Height == height);
            Entry entry;
            if (i >= 0)
            {
                entry = _idle[i];
                _idle.RemoveAt(i);
                _idleBytes -= bytes;
                _reused++;
            }
            else
            {
                while (TotalBytes > _budget - bytes) EvictOldest();
                entry = new Entry { Width = width, Height = height };
                entry.Id = _device.Create(width, height);
                _created++;
            }
            _activeBytes += bytes;
            _peakBytes = Math.Max(_peakBytes, TotalBytes);
            _live.Add(entry);
            return new Lease(this, entry);
        }
        internal void UploadRows(Lease lease, int y, int rows, ReadOnlyMemory<byte> rgba)
        {
            Verify();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _uploadCalls++;
            try
            {
                if (y == 0 && rows == lease.Height)
                    _device.Upload(lease.TextureId, lease.Width, lease.Height, rgba);
                else if (_device is IChunkTextureRowDevice device)
                    device.UploadRows(lease.TextureId, lease.Width, lease.Height, y, rows, rgba);
                else throw new NotSupportedException();
                _uploadedBytes += rgba.Length;
            }
            catch { _uploadFailures++; throw; }
            finally { _uploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start; }
        }
        internal void Discard(Lease lease)
        {
            Verify();
            var entry = lease.EntryFor(this);
            _quarantine.EnsureCapacity(_quarantine.Count + 1);
            try { _device.Delete(entry.Id); _deleted++; }
            catch { _quarantine.Add(entry); _quarantineBytes += entry.Bytes; }
            _live.Remove(entry);
            _activeBytes -= entry.Bytes;
            lease.Detach();
        }
        private void Return(Entry entry)
        {
            Verify();
            if (!_live.Contains(entry)) throw new InvalidOperationException("Unknown lease.");
            if (_maxIdle == 0)
            {
                _device.Delete(entry.Id);
                _deleted++;
            }
            else
            {
                _idle.EnsureCapacity(_idle.Count + 1);
                if (_idle.Count >= _maxIdle) EvictOldest();
                _idle.Add(entry);
                _idleBytes += entry.Bytes;
            }
            _live.Remove(entry);
            _activeBytes -= entry.Bytes;
        }
        // Explicit notification only: caller guarantees the resource namespace is destroyed.
        // Never issue GL deletes against a replacement context.
        public void AbandonDestroyedContext()
        {
            VerifyOwnerThread();
            if (_disposed) return;
            IsAbandoned = true;
            _disposed = true;
            _live.Clear(); _idle.Clear(); _quarantine.Clear();
            _activeBytes = _idleBytes = _quarantineBytes = 0;
        }
        public void Dispose()
        {
            if (_disposed) return;
            Verify();
            if (_live.Count != 0) throw new InvalidOperationException("Return all leases before disposing the pool.");
            while (_idle.Count != 0)
            {
                var e = _idle[_idle.Count - 1];
                _device.Delete(e.Id);
                _idle.RemoveAt(_idle.Count - 1);
                _idleBytes -= e.Bytes;
                _deleted++;
            }
            while (_quarantine.Count != 0)
            {
                var e = _quarantine[_quarantine.Count - 1];
                _device.Delete(e.Id);
                _quarantine.RemoveAt(_quarantine.Count - 1);
                _quarantineBytes -= e.Bytes;
                _deleted++;
            }
            _disposed = true;
        }
        public sealed class Lease : IDisposable
        {
            private ChunkTexturePool _owner;
            private readonly Entry _entry;
            internal Lease(ChunkTexturePool owner, Entry entry) { _owner = owner; _entry = entry; }
            internal Entry EntryFor(ChunkTexturePool owner) => ReferenceEquals(_owner, owner) ? _entry : throw new InvalidOperationException();
            internal void Detach() => _owner = null;
            public uint TextureId
            {
                get
                {
                    var owner = _owner ?? throw new ObjectDisposedException(nameof(Lease));
                    owner.Verify();
                    return _entry.Id;
                }
            }
            public int Width => _entry.Width;
            public int Height => _entry.Height;
            public void Dispose()
            {
                if (_owner == null) return;
                _owner.VerifyOwnerThread();
                if (!_owner.IsAbandoned) _owner.Return(_entry);
                _owner = null;
            }
        }
    }
}
