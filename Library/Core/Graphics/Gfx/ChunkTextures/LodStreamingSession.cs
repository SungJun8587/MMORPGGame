#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Graphics.Chunked;

namespace Core.Gfx.ChunkTextures;

/// <summary>
/// Owns LOD caches and loaders; borrows the source and texture pool.
/// Frame, stop initiation and final disposal belong to the pool's render thread.
/// Source reads never access GL. StopAsync can be polled without blocking the render thread.
/// </summary>
public sealed class LodStreamingSession : IDisposable
{
    private readonly ChunkTexturePool _pool;
    private readonly LodFrameCoordinator _coordinator;
    private readonly ChunkLoader[] _loaders;
    private readonly SemaphoreSlim _readSlots;
    private Task? _stop;
    private bool _disposed, _inFrame;

    // Route every read through the geometry-validating LOD catalog and shared admission limit.
    private sealed class LevelSource(LodChunkSource catalog, int level, SemaphoreSlim slots)
        : IChunkSource
    {
        private readonly IChunkSource _inner = catalog.GetSource(level);
        public int Width => _inner.Width;
        public int Height => _inner.Height;
        public int ChunkSize => _inner.ChunkSize;
        public int Columns => _inner.Columns;
        public int Rows => _inner.Rows;
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await catalog.ReadChunkAsync(new LodChunkKey(key, level), ct)
                    .ConfigureAwait(false);
            }
            finally { slots.Release(); }
        }
    }

    public LodStreamingSession(LodChunkSource source, ChunkTexturePool pool,
        long cpuBudgetBytes, int maxConcurrentReads = 2)
    {
        ArgumentNullException.ThrowIfNull(source);
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _pool.Verify();
        if (maxConcurrentReads is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentReads));
        // Equal per-level budgets match LodFrameCoordinator. Fail early instead of
        // scheduling an endless decode/rejection loop when even one tile cannot fit.
        for (int level = 0; level < source.LevelCount; level++)
        {
            var src = source.GetSource(level);
            long bytes = checked((long)Math.Min(src.Width, src.ChunkSize) *
                Math.Min(src.Height, src.ChunkSize) * 4);
            if (bytes > int.MaxValue) throw new ArgumentException("Chunk too large.", nameof(source));
            // ArrayPool commonly rounds up to a power of two (minimum bucket 16).
            long expectedRent = 16;
            while (expectedRent < bytes) expectedRent <<= 1;
            long levelBudget = cpuBudgetBytes / source.LevelCount +
                (level == 0 ? cpuBudgetBytes % source.LevelCount : 0);
            if (levelBudget < expectedRent)
                throw new ArgumentOutOfRangeException(nameof(cpuBudgetBytes),
                    "Each LOD CPU cache must hold at least one maximum-size chunk.");
        }
        _coordinator = new LodFrameCoordinator(source, pool, cpuBudgetBytes);
        _readSlots = new SemaphoreSlim(maxConcurrentReads, maxConcurrentReads);
        _loaders = new ChunkLoader[source.LevelCount];
        int opened = 0;
        try
        {
            for (; opened < _loaders.Length; ++opened)
                _loaders[opened] = new ChunkLoader(
                    new LevelSource(source, opened, _readSlots),
                    _coordinator.GetCpuCache(opened), maxConcurrentReads);
        }
        catch
        {
            for (int i = 0; i < opened; ++i) _loaders[i].Dispose();
            _readSlots.Dispose();
            _coordinator.Dispose();
            throw;
        }
    }

    public int LevelCount => _loaders.Length;

    private void Verify()
    {
        _pool.VerifyOwnerThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public LodFrameDiagnostics LastFrame
    {
        get { Verify(); return _coordinator.LastFrame; }
    }

    public LodMemoryDiagnostics GetMemoryDiagnostics()
    {
        Verify();
        return _coordinator.GetMemoryDiagnostics();
    }

    public ChunkStreamingSnapshot GetStreamingDiagnostics(int level)
    {
        Verify();
        return _loaders[level].GetStreamingSnapshot();
    }

    public (long Failures, long Scheduled, long Dispatched, long Recovered,
        long Exhausted, int Tracked) GetRetryDiagnostics(int level)
    {
        Verify();
        return _loaders[level].GetRetrySnapshot();
    }

    /// <summary>Submit resident draws synchronously, then publish the new request plan.
    /// The draw callback may not retain texture IDs or re-enter this session.</summary>
    public LodPromotionFrame RunFrame(IEnumerable<ChunkKey> visible, int desiredLevel,
        ChunkUploadBudget budget, Action<LodChunkKey, uint> draw, int maxPromotions = 2)
    {
        Verify();
        if (_stop != null) throw new InvalidOperationException("Streaming session is stopping.");
        if (_inFrame) throw new InvalidOperationException("Nested frame.");
        _inFrame = true;
        try
        {
            var plan = _coordinator.RunFrame(visible, desiredLevel, budget, draw, maxPromotions);
            var requests = new List<ChunkKey>[_loaders.Length];
            for (int i = 0; i < requests.Length; i++) requests[i] = new();
            foreach (var key in plan.Requests) requests[key.Level].Add(key.Key);
            // Replace every level's request generation, including empty ones.
            // Publish coarser coverage before fine upgrades; semaphore bounds total actual reads.
            for (int i = requests.Length - 1; i >= 0; i--)
                _loaders[i].RequestGeneration(requests[i]);
            return plan;
        }
        finally { _inFrame = false; }
    }

    /// <summary>Cancel pending demand when the region is not being rendered.
    /// Resident caches are retained; the next frame publishes fresh requests.</summary>
    public void Suspend()
    {
        Verify();
        if (_inFrame) throw new InvalidOperationException("Cannot suspend during a frame.");
        if (_stop != null) return;
        foreach (var loader in _loaders)
            loader.RequestGeneration(Array.Empty<ChunkKey>());
    }

    /// <summary>Stop all CPU workers. Await/poll outside frame; no GL calls in completion.</summary>
    public Task StopAsync()
    {
        Verify();
        if (_inFrame) throw new InvalidOperationException("Cannot stop during a frame.");
        if (_stop != null) return _stop;
        var stops = new Task[_loaders.Length];
        for (int i = 0; i < stops.Length; i++)
            stops[i] = _loaders[i].DisposeAsync().AsTask();
        _stop = Task.WhenAll(stops);
        return _stop;
    }

    /// <summary>Finish on the render thread with the original context current.
    /// For nonblocking teardown, wait for StopAsync completion before calling.</summary>
    public void Dispose()
    {
        _pool.VerifyOwnerThread();
        if (_disposed) return;
        if (_inFrame) throw new InvalidOperationException("Cannot dispose during a frame.");
        try { StopAsync().GetAwaiter().GetResult(); }
        finally
        {
            _coordinator.Dispose();
            _readSlots.Dispose();
            _disposed = true;
        }
    }
}
