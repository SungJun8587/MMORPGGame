using Core.Graphics.Chunked;
using Xunit;

namespace Core.Tests;

[CollectionDefinition("Chunked memory isolation", DisableParallelization = true)]
public sealed class ChunkedMemoryCollection { }

[Collection("Chunked memory isolation")]

public sealed class ChunkedTests
{
    static void Check(bool condition, string message)
    {
        Assert.True(condition, message);
    }

    static ChunkBuffer Make(int size = 16)
    {
        var b = ChunkBuffer.Rent(size, size);
        b.Memory.Span.Fill(42);
        return b;
    }

    static void NoLeaks(ChunkMemorySnapshot before)
    {
        var after = ChunkMemoryTracker.GetSnapshot();
        Check(after.ActiveBuffers == before.ActiveBuffers, "Buffer leak");
        Check(after.ActiveReferences == before.ActiveReferences, "Reference leak");
        Check(after.ActiveRentedBytes == before.ActiveRentedBytes, "Rented byte leak");
        Check(after.ActiveLogicalBytes == before.ActiveLogicalBytes, "Logical byte leak");
        Check(after.RentCount - before.RentCount == after.ReturnCount - before.ReturnCount,
            "Rent/return imbalance");
    }

    static void Ownership()
    {
        var b = Make();
        using var lease = b.AcquireLease();
        Parallel.For(0, 2000, _ =>
        {
            using var own = lease.Retain();
            Check(own.Span[0] == 42, "Corrupt pixel");
        });
        b.Release();
        Check(b.ReferenceCount == 1, "Expected one lease");
        Parallel.For(0, 100, _ => lease.Dispose());
        Check(b.ReferenceCount == 0 && !b.TryAddRef(), "Released buffer revived");
    }

    static void Budget()
    {
        var a = Make(17);
        int bytes = a.RentedByteLength;
        using var cache = new ChunkCache(2L * bytes);
        var k = new ChunkKey(0, 0);
        var j = new ChunkKey(1, 0);
        var m = new ChunkKey(2, 0);
        Check(cache.TryAddOwned(k, a), "Admission failed");
        Check(cache.TryAddOwned(j, Make(17)), "Admission failed");
        cache.SetVisibleChunks(new[] { k });
        using var lease = cache.Acquire(j) ?? throw new Exception("Missing lease");
        Check(cache.TryAddOwned(m, Make(17)), "Eviction admission failed");
        Check(cache.Contains(k) && !cache.Contains(j), "Protected LRU failed");
        Check(lease.Span[0] == 42, "Evicted lease invalid");
        cache.SetVisibleChunks(new[] { k, m });
        Check(!cache.TryAddOwned(j, Make(17)), "Protected admission accepted");
        Check(cache.Contains(k) && cache.Contains(m), "Rejection mutated cache");
        Check(!cache.TryAddOwned(j, Make(128)), "Oversized admission accepted");
        using var retained = cache.Acquire(k) ?? throw new Exception("Missing protected key");
        Check(cache.TryAddOwned(k, a.Retain()), "Duplicate admission failed");
        Check(cache.TryAddOwned(k, Make(17)), "Replacement failed");
        var d = cache.GetDiagnostics();
        Check(d.RentedBytes == 2L * bytes && d.LogicalBytes == 2L * 17 * 17 * 4, "Accounting");
        Check(d.Admissions == 4 && d.DuplicateAdmissions == 1 && d.Replacements == 1, "Admission counters");
        Check(d.Rejections == 2 && d.ProtectionRejections == 1 && d.OversizedRejections == 1, "Rejection counters");
        Check(d.BudgetEvictions == 1 && d.Hits == 2, "Lookup/eviction counters");
        Check(cache.Acquire(j) == null && cache.GetDiagnostics().Misses == 1, "Miss counter");
        cache.Clear();
        Check(cache.Count == 0 && cache.UsedBytes == 0 && !cache.IsDisposed, "Clear");
        Check(cache.TryAddOwned(k, Make()), "Reuse after clear");
        cache.Dispose();
        cache.Dispose();
        Check(!cache.TryAddOwned(k, Make()), "Admission after dispose");
        Check(cache.GetDiagnostics().DisposedRejections == 1, "Disposed rejection counter");
        Check(retained.Span[0] == 42, "Lease invalid after dispose");
    }

    static void ConcurrentCache(int iterations)
    {
        using var cache = new ChunkCache(64 * 1024);
        Parallel.For(0, 8, worker =>
        {
            var random = new Random(12345 + worker);
            for (int i = 0; i < iterations; i++)
            {
                var key = new ChunkKey(random.Next(128), 0);
                switch (random.Next(5))
                {
                    case 0: cache.TryAddOwned(key, Make()); break;
                    case 1:
                        using (var lease = cache.Acquire(key))
                            if (lease != null) Check(lease.Span[0] == 42, "Corrupt cache pixel");
                        break;
                    case 2: cache.Remove(key); break;
                    case 3: cache.SetVisibleChunks(new[] { key }); break;
                    case 4: if (i % 97 == 0) cache.Clear(); break;
                }
                var s = cache.GetMemorySnapshot();
                Check(s.RentedBytes >= 0 && s.RentedBytes <= s.BudgetBytes &&
                    s.LogicalBytes >= 0 && s.LogicalBytes <= s.RentedBytes, "Budget invariant");
            }
        });
    }

    static async Task LateCompletion()
    {
        using var cache = new ChunkCache(65536);
        var source = new GatedSource();
        using var loader = new ChunkLoader(source, cache, 1);
        int ready = 0;
        loader.ChunkReady += _ => Interlocked.Increment(ref ready);
        try
        {
            loader.Request(new[] { new ChunkKey(0, 0), new ChunkKey(0, 0) });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cache.Dispose();
        }
        finally { source.Proceed.TrySetResult(true); }
        // Wait for admission rejection before disposing loader, which joins its workers.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (cache.GetDiagnostics().DisposedRejections == 0)
            await Task.Delay(1, timeout.Token);
        Check(cache.Count == 0, "Late completion repopulated cache");
        Check(Volatile.Read(ref ready) == 0, "Unexpected ready event");
        Check(source.Reads == 1, "Duplicate decode");
    }

    static async Task RequestGeneration(bool keep)
    {
        using var cache = new ChunkCache(65536);
        var source = new GatedSource(ignoreCancellation: true);
        using var loader = new ChunkLoader(source, cache, 1);
        var key = new ChunkKey(0, 0);
        try
        {
            long first = loader.RequestGeneration(new[] { key });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            long second = loader.RequestGeneration(keep ? new[] { key } : Array.Empty<ChunkKey>());
            Check(second == first + 1, "Generation not advanced");
        }
        finally { source.Proceed.TrySetResult(true); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(1, timeout.Token);
        Check(cache.Contains(key) == keep, "Incorrect generation adoption");
        Check(loader.GetRequestSnapshot().StaleCompletions == (keep ? 0 : 1), "Stale counter");
        Check(source.Reads == 1, "Duplicate decode");
    }

    static async Task VisiblePriority()
    {
        using var cache = new ChunkCache(65536);
        var source = new PrioritySource();
        using var loader = new ChunkLoader(source, cache, 2);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        var c = new ChunkKey(2, 0);
        var split = ChunkGrid.SplitChunks(source, 15.5, 0, 1, 16);
        Check(split.Visible.Count == 2 && split.Prefetch.Count == 1, "Fractional viewport");
        try
        {
            loader.RequestGeneration(new[] { a }, new[] { b, c, a });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var snapshot = loader.GetPrioritySnapshot();
            Check(snapshot.VisibleLoading == 1 && snapshot.PrefetchPending == 2, "Priority barrier");
            loader.RequestGeneration(new[] { a, c }, new[] { b });
            await source.Promoted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!source.Prefetched.Task.IsCompleted, "Prefetch started before visible completion");
        }
        finally { source.Proceed.TrySetResult(true); }
        await source.Prefetched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(1, timeout.Token);
        Check(cache.Contains(a) && cache.Contains(b) && cache.Contains(c), "Missing priority result");
        Check(cache.GetProtectionSnapshot().ResidentProtected == 2, "Visible protection");
    }

    sealed class PrioritySource : IChunkSource
    {
        public int Width => 48;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 3;
        public int Rows => 1;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Promoted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Prefetched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            if (key.Equals(new ChunkKey(0,0))) { Started.TrySetResult(true); await Proceed.Task.WaitAsync(ct); }
            else if (key.Equals(new ChunkKey(2,0))) { Promoted.TrySetResult(true); await Proceed.Task.WaitAsync(ct); }
            else Prefetched.TrySetResult(true);
            return Make();
        }
    }

    sealed class GatedSource : IChunkSource
    {
        public int Width => 16;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 1;
        public int Rows => 1;
        private readonly bool _ignoreCancellation;
        public GatedSource(bool ignoreCancellation = false) => _ignoreCancellation = ignoreCancellation;
        public int Reads;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            Started.TrySetResult(true);
            await Proceed.Task.WaitAsync(_ignoreCancellation ? CancellationToken.None : ct);
            return Make();
        }
    }

    static async Task CancellationReentry()
    {
        using var cache = new ChunkCache(65536);
        var source = new CancelSource();
        using var loader = new ChunkLoader(source, cache, 1);
        var key = new ChunkKey(0, 0);
        try
        {
            loader.Request(new[] { key });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            loader.Request(Array.Empty<ChunkKey>());
            await source.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            loader.Request(new[] { key });
        }
        finally { source.Retire.TrySetResult(true); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!cache.Contains(key) || loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(1, timeout.Token);
        var stats = loader.GetCancellationSnapshot();
        Check(stats.Requested == 1 && stats.Completed == 1 && stats.Requeued == 1, "Cancellation counters");
        Check(source.Reads == 2, "Reentry decode count");
    }

    sealed class CancelSource : IChunkSource
    {
        public int Width => 16;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 1;
        public int Rows => 1;
        public int Reads;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Retire = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Reads) == 1)
            {
                Started.TrySetResult(true);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Cancelled.TrySetResult(true);
                    await Retire.Task;
                    throw;
                }
            }
            return Make();
        }
    }

    static async Task ContentInvalidation()
    {
        using var cache = new ChunkCache(65536);
        var source = new RevisionSource();
        using var loader = new ChunkLoader(source, cache, 4);
        var key = new ChunkKey(0, 0);
        try
        {
            loader.Request(new[] { key });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Parallel.For(0, 100, _ => loader.Request(new[] { key, key }));
            Check(source.Reads == 1, "Duplicate flight");
            Volatile.Write(ref source.Pixel, 99);
            Check(loader.Invalidate(key), "Invalidate failed");
            Parallel.For(0, 100, _ => loader.Request(new[] { key, key }));
            Check(source.Reads == 1, "Overlapping revision decode");
        }
        finally { source.Proceed.TrySetResult(true); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!cache.Contains(key) || loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(1, timeout.Token);
        using var lease = cache.Acquire(key) ?? throw new Exception("Missing revision");
        Check(lease.Span[0] == 99 && source.Reads == 2, "Stale revision or duplicate decode");
        Check(loader.GetDeduplicationSnapshot().Coalesced >= 200, "Coalescing counter");
        Check(loader.GetRequestSnapshot().StaleCompletions == 1, "Old revision not discarded");
    }

    sealed class RevisionSource : IChunkSource
    {
        public int Width => 16;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 1;
        public int Rows => 1;
        public int Reads;
        public int Pixel = 42;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            int pixel = Volatile.Read(ref Pixel);
            if (Interlocked.Increment(ref Reads) == 1)
            {
                Started.TrySetResult(true);
                await Proceed.Task; // intentionally ignores cancellation
            }
            var b = Make();
            b.Memory.Span.Fill((byte)pixel);
            return b;
        }
    }

    static async Task SchedulerReservation()
    {
        using var cache = new ChunkCache(65536);
        var source = new SchedulerSource();
        using var loader = new ChunkLoader(source, cache, 2);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        var c = new ChunkKey(2, 0);
        try
        {
            loader.SetConcurrencyLimits(2, 0);
            loader.RequestGeneration(Array.Empty<ChunkKey>(), new[] { a, b });
            Check(loader.GetSchedulerSnapshot().Active == 0, "Disabled prefetch");
            loader.SetConcurrencyLimits(2, 1);
            await source.First.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(loader.GetSchedulerSnapshot().NonVisibleActive == 1, "Prefetch limit");
            loader.RequestGeneration(new[] { c }, new[] { a, b });
            await source.Visible.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!source.Second.Task.IsCompleted, "Reserved slot violated");
            loader.SetConcurrencyLimits(1, 0);
        }
        finally { source.Proceed.TrySetResult(true); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(1, timeout.Token);
        Check(!source.Second.Task.IsCompleted, "Prefetch not paused");
        loader.SetConcurrencyLimits(2, 1);
        await source.Second.Task.WaitAsync(timeout.Token);
        while (!cache.Contains(b)) await Task.Delay(1, timeout.Token);
        Check(loader.GetSchedulerSnapshot().Dispatches == 3, "Dispatch count");
    }

    sealed class SchedulerSource : IChunkSource
    {
        public int Width => 48;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 3;
        public int Rows => 1;
        public readonly TaskCompletionSource<bool> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Visible = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            if (key.X == 0) First.TrySetResult(true);
            else if (key.X == 1) Second.TrySetResult(true);
            else Visible.TrySetResult(true);
            await Proceed.Task.WaitAsync(ct);
            return Make();
        }
    }

    static async Task RetryRecovery()
    {
        using var cache = new ChunkCache(65536);
        var source = new RetrySource();
        using var loader = new ChunkLoader(source, cache, 2);
        var a = new ChunkKey(0, 0);
        var b = new ChunkKey(1, 0);
        loader.RequestGeneration(new[] { a, b });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!cache.Contains(a) || loader.GetRetrySnapshot().Exhausted == 0)
            await Task.Delay(5, timeout.Token);
        for (int i = 0; i < 10; i++) loader.RequestGeneration(new[] { a, b });
        Check(source.ReadsA == 3 && source.ReadsB == 1, "Retry policy");
        var stats = loader.GetRetrySnapshot();
        Check(stats.Scheduled == 2 && stats.Recovered == 1 && stats.Exhausted == 1,
            "Retry counters");
        loader.Invalidate(b);
        while (loader.GetRetrySnapshot().Exhausted < 2)
            await Task.Delay(5, timeout.Token);
        Check(source.ReadsB == 2, "Invalidation must reset terminal failure");
    }

    sealed class RetrySource : IChunkSource
    {
        public int Width => 32;
        public int Height => 16;
        public int ChunkSize => 16;
        public int Columns => 2;
        public int Rows => 1;
        public int ReadsA, ReadsB;
        public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (key.X == 1)
            {
                Interlocked.Increment(ref ReadsB);
                throw new InvalidDataException("Permanent test failure");
            }
            if (Interlocked.Increment(ref ReadsA) <= 2)
                throw new IOException("Transient test failure");
            return ValueTask.FromResult(Make());
        }
    }

    static async Task Lifecycle()
    {
        using var cache = new ChunkCache(65536);
        var source = new GatedSource();
        var loader = new ChunkLoader(source, cache, 2);
        var notified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loader.ChunkReady += _ => throw new InvalidOperationException("Subscriber test");
        loader.ChunkReady += _ =>
        {
            loader.Dispose(); // Must not join the current worker.
            notified.TrySetResult(true);
        };
        try
        {
            loader.Request(new[] { new ChunkKey(0, 0) });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            source.Proceed.TrySetResult(true);
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(loader.DisposeAsync().AsTask(), Task.Run(loader.Dispose))
                .WaitAsync(TimeSpan.FromSeconds(5));
            var stats = loader.GetLifecycleSnapshot();
            Check(stats.Stopped && stats.SubscriberFaults == 1, "Lifecycle diagnostics");
            loader.Request(new[] { new ChunkKey(0, 0) });
            Check(!loader.Invalidate(new ChunkKey(0, 0)), "Closed loader accepted edit");
            loader.SetConcurrencyLimits(1, 0);
        }
        finally
        {
            source.Proceed.TrySetResult(true);
            await loader.DisposeAsync();
        }
    }


    static void DirectionalPrediction()
    {
        var source = new PredictionSource();
        var planner = new DirectionalPrefetchPlanner();
        var first = planner.Update(source, 64, 64, 32, 32, 0);
        Check(first.PredictionReset && first.LookAheadX == 0, "Initial prediction");
        var east = planner.Update(source, 80, 64, 32, 32, .1);
        Check(east.LookAheadX > 0 && east.LookAheadX <= 48, "East prediction");
        Check(east.Visible.SequenceEqual(ChunkGrid.SplitChunks(source,80,64,32,32).Visible),
            "Visible priority changed");
        Check(!east.Visible.Intersect(east.Prefetch).Any() &&
            east.Prefetch.Distinct().Count() == east.Prefetch.Count, "Duplicate keys");
        Check(east.Prefetch.Any(k => k.X >= 8), "Missing forward coverage");
        var west = planner.Update(source, 64, 64, 32, 32, .2, maxPrefetch: 4);
        Check(west.LookAheadX < 0 && west.Prefetch.Count <= 4, "Reversal or cap");
        var stop = planner.Update(source, 64, 64, 32, 32, .3);
        Check(stop.LookAheadX == 0 && stop.LookAheadY == 0, "Stationary");
        var jump = planner.Update(source, 224, 224, 32, 32, .4);
        Check(jump.PredictionReset && jump.LookAheadX == 0, "Teleport");
        Check(jump.Prefetch.All(k => k.X >= 0 && k.X < source.Columns &&
            k.Y >= 0 && k.Y < source.Rows), "World bounds");
        planner.Reset();
        Check(planner.Update(source, 0, 0, 32, 32, .5, maxPrefetch: 0)
            .Prefetch.Count == 0, "Disabled prefetch");
    }

    sealed class PredictionSource : IChunkSource
    {
        public int Width => 256;
        public int Height => 256;
        public int ChunkSize => 16;
        public int Columns => 16;
        public int Rows => 16;
        public ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
            => throw new NotSupportedException();
    }

    static async Task StreamingDiagnostics()
    {
        using var cache = new ChunkCache(65536);
        var source = new GatedSource();
        await using var loader = new ChunkLoader(source, cache, 1);
        var key = new ChunkKey(0, 0);
        try
        {
            loader.RequestGeneration(new[] { key });
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var running = loader.GetStreamingSnapshot();
            Check(running.Dispatches == 1 && running.Active == 1 &&
                running.Queue.Samples == 1 && running.Admitted == 0, "Running metrics");
            source.Proceed.TrySetResult(true);
            await loader.DisposeAsync(); // shutdown can race admission; use separate test below
        }
        finally { source.Proceed.TrySetResult(true); }
        var stopped = loader.GetStreamingSnapshot();
        Check(stopped.Active == 0 && stopped.Retired == 1 &&
            stopped.Read.Samples == 1, "Retired metrics");
        Check(stopped.LifetimeSlotUtilization >= 0 &&
            stopped.LifetimeSlotUtilization <= 1, "Slot utilization");

        using var cache2 = new ChunkCache(65536);
        var source2 = new GatedSource();
        await using var loader2 = new ChunkLoader(source2, cache2, 1);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        loader2.ChunkReady += _ => ready.TrySetResult(true);
        try
        {
            loader2.RequestGeneration(new[] { key });
            source2.Proceed.TrySetResult(true);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var done = loader2.GetStreamingSnapshot();
            Check(done.Admitted == 1 && done.Admission.Samples == 1 &&
                done.VisibleDispatches == 1 && done.PrefetchDispatches == 0, "Admission metrics");
            Check(done.Admission.P99Ms >= done.Read.P50Ms &&
                done.Read.P99Ms >= done.Read.P50Ms, "Latency ordering");
        }
        finally { source2.Proceed.TrySetResult(true); }
    }


    // Mixed workload: concurrent publishers, moving viewport, edits, retries,
    // bounded cache, and a stable final viewport to verify recovery.
    static async Task MixedStreaming(int seed, int iterations)
    {
        var source = new MixedSource();
        using var cache = new ChunkCache(8 * 1024);
        await using var loader = new ChunkLoader(source, cache, 4);
        int operations = Math.Clamp(iterations / 20, 100, 1000);
        int ready = 0;
        loader.ChunkReady += _ => Interlocked.Increment(ref ready);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var publishers = Enumerable.Range(0, 3).Select(worker => Task.Run(async () =>
        {
            var rng = new Random(unchecked(seed * 31 + worker));
            var planner = new DirectionalPrefetchPlanner();
            for (int i = 0; i < operations; i++)
            {
                ct.ThrowIfCancellationRequested();
                int x = rng.Next(15), y = rng.Next(15);
                var plan = planner.Update(source, x * 16, y * 16, 32, 32,
                    i * .016, maxPrefetch: 12);
                loader.RequestGeneration(plan.Visible, plan.Prefetch);
                if (i % 5 == 0)
                {
                    var key = new ChunkKey(x, y);
                    source.Edit(key);
                    loader.Invalidate(key);
                }
                if (i % 11 == 0)
                    loader.SetConcurrencyLimits(1 + worker, worker == 0 ? 0 : 1);
                var memory = cache.GetMemorySnapshot();
                Check(memory.RentedBytes >= 0 && memory.RentedBytes <= memory.BudgetBytes,
                    "Mixed workload budget");
                if (i % 4 == 0) await Task.Delay(1, ct);
            }
        }, ct)).ToArray();
        await Task.WhenAll(publishers);
        // Stop injecting faults and publish a stable viewport after all edits.
        Volatile.Write(ref source.FaultsEnabled, 0);
        loader.SetConcurrencyLimits(4, 0);
        var final = new[] { new ChunkKey(0, 0), new ChunkKey(1, 0),
                            new ChunkKey(0, 1), new ChunkKey(1, 1) };
        loader.RequestGeneration(final);
        foreach (var key in final) loader.Invalidate(key);
        while (!final.All(cache.Contains) || loader.GetRequestSnapshot().Loading != 0)
            await Task.Delay(2, ct);
        foreach (var key in final)
        {
            using var lease = cache.Acquire(key) ?? throw new Exception("Final visible missing");
            Check(lease.Span[0] == source.Pixel(key), "Stale final content");
        }
        await loader.DisposeAsync();
        var m = loader.GetStreamingSnapshot();
        var life = loader.GetLifecycleSnapshot();
        Check(m.Active == 0 && m.Pending == 0 && m.Dispatches == m.Retired,
            "Mixed workload flight accounting");
        Check(m.VisibleDispatches + m.PrefetchDispatches == m.Dispatches &&
            m.Admitted <= m.Retired && m.LifetimeSlotUtilization >= 0 &&
            m.LifetimeSlotUtilization <= 1, "Mixed workload metrics");
        Check(life.Stopped && life.WorkerFaults == 0 && life.SubscriberFaults == 0,
            "Mixed workload lifecycle");
        Check(loader.GetRetrySnapshot().Tracked == 0, "Retry state after shutdown");
        Check(source.Active == 0 && source.Duplicates == 0, "Concurrent duplicate read");
        int events = Volatile.Read(ref ready);
        loader.RequestGeneration(final);
        await Task.Delay(5, ct);
        Check(Volatile.Read(ref ready) == events, "Event after shutdown");
    }

    sealed class MixedSource : IChunkSource
    {
        public int Width => 256;
        public int Height => 256;
        public int ChunkSize => 16;
        public int Columns => 16;
        public int Rows => 16;
        private readonly int[] _pixels = new int[256];
        private readonly int[] _active = new int[256];
        private int _reads;
        public int FaultsEnabled = 1;
        public int Active, Duplicates;
        private static int Index(ChunkKey key) => key.Y * 16 + key.X;
        public void Edit(ChunkKey key) => Interlocked.Increment(ref _pixels[Index(key)]);
        public byte Pixel(ChunkKey key) => unchecked((byte)Volatile.Read(ref _pixels[Index(key)]));
        public async ValueTask<ChunkBuffer> ReadChunkAsync(ChunkKey key, CancellationToken ct)
        {
            int index = Index(key);
            if (Interlocked.Increment(ref _active[index]) != 1)
                Interlocked.Increment(ref Duplicates);
            Interlocked.Increment(ref Active);
            try
            {
                byte pixel = Pixel(key);
                int read = Interlocked.Increment(ref _reads);
                await Task.Delay(1 + read % 3, ct).ConfigureAwait(false);
                if (Volatile.Read(ref FaultsEnabled) != 0 && read % 7 == 0)
                    throw new IOException("Injected transient I/O fault");
                var buffer = ChunkBuffer.Rent(16, 16);
                buffer.Memory.Span.Fill(pixel);
                return buffer;
            }
            finally
            {
                Interlocked.Decrement(ref _active[index]);
                Interlocked.Decrement(ref Active);
            }
        }
    }

    [Fact]
    public void BufferOwnership()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        Ownership();
        NoLeaks(before);
    }

    [Fact]
    public void CacheBudget()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        Budget();
        NoLeaks(before);
    }

    [Fact]
    public void ConcurrentCacheStress()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        ConcurrentCache(ReadPositive("CHUNKED_TEST_ITERATIONS", 5000));
        NoLeaks(before);
    }

    [Fact]
    public async Task LateCompletionAfterCacheDisposal()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await LateCompletion();
        NoLeaks(before);
    }

    [Fact]
    public async Task ObsoleteRequest()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await RequestGeneration(false);
        NoLeaks(before);
    }

    [Fact]
    public async Task RetainedRequest()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await RequestGeneration(true);
        NoLeaks(before);
    }

    [Fact]
    public async Task VisibleFirst()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await VisiblePriority();
        NoLeaks(before);
    }

    [Fact]
    public async Task CancelledRequestReentry()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await CancellationReentry();
        NoLeaks(before);
    }

    [Fact]
    public async Task ContentRevision()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await ContentInvalidation();
        NoLeaks(before);
    }

    [Fact]
    public async Task WorkerReservation()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await SchedulerReservation();
        NoLeaks(before);
    }

    [Fact]
    public async Task RetryAndCooldown()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await RetryRecovery();
        NoLeaks(before);
    }

    [Fact]
    public async Task WorkerLifecycle()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await Lifecycle();
        NoLeaks(before);
    }

    [Fact]
    public void DirectionalPrefetch()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        DirectionalPrediction();
        NoLeaks(before);
    }

    [Fact]
    public async Task StreamingStatistics()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        await StreamingDiagnostics();
        NoLeaks(before);
    }

    [Fact]
    public async Task MixedStreamingStress()
    {
        var before = ChunkMemoryTracker.GetSnapshot();
        int rounds = ReadPositive("CHUNKED_TEST_ROUNDS", 1);
        int iterations = ReadPositive("CHUNKED_TEST_ITERATIONS", 5000);
        for (int i = 0; i < rounds; i++)
        {
            await MixedStreaming(i + 1, iterations);
            NoLeaks(before);
        }
        NoLeaks(before);
    }

    private static int ReadPositive(string name, int fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (value is null) return fallback;
        Assert.True(int.TryParse(value, out int result) && result > 0,
            $"{name} must be a positive integer.");
        return result;
    }
}
