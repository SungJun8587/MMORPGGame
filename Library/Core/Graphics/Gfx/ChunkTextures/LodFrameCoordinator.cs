using System;
using System.Collections.Generic;
using System.Diagnostics;
using Core.Graphics.Chunked;

namespace Core.Gfx.ChunkTextures;

// Owns per-level caches, borrows pool and source. Render thread only.
// Stop all external loaders before disposing. Do not mutate caches from draw callbacks.
public sealed class LodFrameCoordinator : IDisposable
{
    private readonly LodChunkSource _source;
    private readonly ChunkTexturePool _pool;
    private readonly LodPromotionPlanner _planner;
    private readonly ChunkCache[] _cpu;
    private readonly ChunkGpuCache[] _gpu;
    private bool _disposed, _open;
    private LodFrameDiagnostics _lastFrame = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<int>(), 0, 0, 0, 0, 0);
    private long _frames, _drawnTotal, _promotionTotal;
    private Dictionary<ChunkKey, (int Target, long Start)> _waiting = new();

    public LodFrameDiagnostics LastFrame { get { Verify(); return _lastFrame; } }

    // Explicit sampling outside the frame; pool totals include all users of the shared pool.
    public LodMemoryDiagnostics GetMemoryDiagnostics()
    {
        Verify();
        var levels = new LodLevelDiagnostics[_cpu.Length];
        for (int i = 0; i < levels.Length; i++)
            levels[i] = new(i, _cpu[i].GetDiagnostics(), _gpu[i].GetDiagnostics(),
                _gpu[i].GetPartialProgress());
        return new(Array.AsReadOnly(levels), _pool.GetMemorySnapshot(), _pool.GetUploadDiagnostics());
    }
    public LodFrameCoordinator(LodChunkSource source, ChunkTexturePool pool, long cpuBudgetBytes)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _pool.Verify();
        if (cpuBudgetBytes < source.LevelCount) throw new ArgumentOutOfRangeException(nameof(cpuBudgetBytes));
        _planner = new(source);
        _cpu = new ChunkCache[source.LevelCount];
        _gpu = new ChunkGpuCache[source.LevelCount];
        for (int i = 0; i < _cpu.Length; i++)
        {
            _cpu[i] = new ChunkCache(cpuBudgetBytes / _cpu.Length + (i == 0 ? cpuBudgetBytes % _cpu.Length : 0));
            _gpu[i] = new ChunkGpuCache(pool, _cpu[i]);
        }
        foreach (var cache in _gpu) cache.Peers = _gpu;
    }
    private void Verify()
    {
        _pool.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
    public ChunkCache GetCpuCache(int level)
    {
        Verify(); _source.GetSource(level); return _cpu[level];
    }

    // Draw callback must submit draws before returning; texture IDs are frame-scoped.
    // Returns the CPU request plan; publish it to external loaders after this call.
    public LodPromotionFrame RunFrame(IEnumerable<ChunkKey> visible, int desiredLevel,
        ChunkUploadBudget budget, Action<LodChunkKey, uint> draw, int maxPromotions = 2)
    {
        Verify();
        if (_open) throw new InvalidOperationException("Nested frame.");
        ArgumentNullException.ThrowIfNull(draw);
        if (budget.MaxBytes < 0 || budget.MaxUploads < 0 || budget.MaxChecks < 0 ||
            !double.IsFinite(budget.MaxMilliseconds) || budget.MaxMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(budget));
        _open = true;
        int opened = 0;
        LodFrameDiagnostics completed = default;
        Dictionary<ChunkKey, (int Target, long Start)> nextWaiting = new();
        bool success = false;
        try
        {
            var plan = _planner.Plan(visible, desiredLevel, k => _gpu[k.Level].IsResident(k.Key), maxPromotions);
            var protect = new HashSet<ChunkKey>[_gpu.Length];
            var requests = new HashSet<ChunkKey>[_gpu.Length];
            for (int i = 0; i < _gpu.Length; i++) { protect[i] = new(); requests[i] = new(); }
            foreach (var p in plan.Presentations)
                if (p.DisplayLevel is int level) protect[level].Add(p.Key);
            foreach (var k in plan.Requests) requests[k.Level].Add(k.Key);
            for (int i = 0; i < _gpu.Length; i++)
            {
                _gpu[i].CancelPartialUnless(requests[i].Contains);
                _gpu[i].BeginFrame(protect[i]);
                opened++;
            }
            // Submit existing coverage first, before any cross-level reclamation.
            int[] distribution = new int[_gpu.Length];
            int drawn = 0, fallback = 0, reached = 0;
            long delayFrames = 0;
            long frame = _frames + 1;
            var actual = new Dictionary<ChunkKey, int>();
            foreach (var p in plan.Presentations)
                if (p.DisplayLevel is int level && _gpu[level].TryGetResident(p.Key, out uint id))
                    {
                    draw(new LodChunkKey(p.Key, level), id);
                    distribution[level]++;
                    drawn++;
                    actual.Add(p.Key, level);
                    if (level > desiredLevel) fallback++;
                }
            foreach (var p in plan.Presentations)
            {
                bool waiting = _waiting.TryGetValue(p.Key, out var old) && old.Target == desiredLevel;
                if (actual.TryGetValue(p.Key, out int level) && level == desiredLevel)
                {
                    if (waiting) { reached++; delayFrames += frame - old.Start; }
                }
                else nextWaiting.Add(p.Key, (desiredLevel, waiting ? old.Start : frame));
            }

            long start = Stopwatch.GetTimestamp(), bytes = 0;
            int attempts = 0, checks = 0;
            bool Time() => Stopwatch.GetElapsedTime(start).TotalMilliseconds < budget.MaxMilliseconds;
            long Admit(long remaining, int rowBytes)
            {
                if (!Time() || attempts >= budget.MaxUploads) return 0;
                long n = Math.Min(remaining, budget.MaxBytes - bytes);
                n -= n % rowBytes;
                if (n == 0) return 0;
                attempts++; bytes += n; return n;
            }
            bool Whole(long n)
            {
                if (!Time() || attempts >= budget.MaxUploads || n > budget.MaxBytes - bytes) return false;
                attempts++; bytes += n; return true;
            }
            foreach (var k in plan.Requests)
            {
                if (checks >= budget.MaxChecks || !Time()) break;
                checks++;
                _gpu[k.Level].TryGetOrUploadCore(k.Key, Whole, out _, Admit);
            }
            completed = new(frame, desiredLevel, plan.Presentations.Count, drawn, fallback,
                plan.Promotions, plan.Requests.Count, checks, attempts, bytes,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, Array.AsReadOnly(distribution),
                nextWaiting.Count, reached, delayFrames, _drawnTotal + drawn,
                _promotionTotal + plan.Promotions);
            success = true;
            return plan;
        }
        catch { _planner.Reset(); _waiting.Clear(); throw; }
        finally
        {
            try
            {
                for (int i = opened - 1; i >= 0; i--) _gpu[i].EndFrame();
                if (success)
                {
                    _lastFrame = completed;
                    _frames = completed.Frame;
                    _drawnTotal = completed.TotalDrawn;
                    _promotionTotal = completed.TotalPlannedPromotions;
                    _waiting = nextWaiting;
                }
            }
            finally { _open = false; }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Verify();
        if (_open) throw new InvalidOperationException("Frame open.");
        foreach (var cache in _gpu) cache.Dispose();
        foreach (var cache in _cpu) cache.Dispose();
        _disposed = true;
    }
}
