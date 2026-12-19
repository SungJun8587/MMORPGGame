using System.Collections.Concurrent;
using System.Diagnostics;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using static Game.Server.Stress.Program;

namespace Game.Server.Stress;

internal static class PersistenceWorkload
{
    private sealed class Backend(bool outageOnce = false) : IPlayerStore
    {
        public readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentDictionary<ulong, uint> Values = new();
        public readonly ConcurrentQueue<ulong> Order = new();
        public int Attempts;
        public Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct) =>
            Task.FromResult(Values.TryGetValue(id, out uint value) ? Snapshot(id, value) : null);

        public async Task SaveAsync(PlayerState state, CancellationToken ct)
        {
            int attempt = Interlocked.Increment(ref Attempts);
            Entered.TrySetResult(true);
            await Resume.Task.WaitAsync(StepTimeout, ct);
            if (outageOnce && attempt == 1) throw new CircuitOpenException();
            Values[state.CharId] = state.Items.Single().Value;
            Order.Enqueue(state.CharId);
        }

        public async Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct)
        {
            foreach (PlayerState state in states) await SaveAsync(state, ct);
        }
    }

    private static PlayerState Snapshot(ulong id, uint value)
    {
        var state = new PlayerState { CharId = id, Level = 1 };
        state.Items.Add(new KeyValuePair<uint, uint>(1, value));
        return state;
    }

    public static async Task<WorkResult> RunMemoryAsync(CancellationToken ct)
    {
        const int capacity = 128;
        var watch = Stopwatch.StartNew();
        var backend = new Backend();
        using var store = new WriteBehindPlayerStore(backend, flushIntervalMs: 10, batchSize: 16,
            memoryQueueCapacity: capacity);
        try
        {
            Check(store.Enqueue(Snapshot(1, 1)), "Initial save rejected.");
            await backend.Entered.Task.WaitAsync(StepTimeout, ct);
            // The first save is in flight. Concurrent producers fill the remaining keys.
            Parallel.For(2, capacity + 1, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
                i => Check(store.Enqueue(Snapshot((ulong)i, 1)), "Save rejected below capacity."));
            Check(store.Pending == capacity, "Unique-key cap count mismatch.");
            Check(!store.Enqueue(Snapshot(capacity + 1, 1)), "Over-capacity key accepted.");
            // Updates of existing keys still succeed and caller mutation cannot affect the queued snapshot.
            Parallel.For(2, capacity + 1, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, i =>
            {
                var state = Snapshot((ulong)i, 2);
                Check(store.Enqueue(state), "Existing key rejected at capacity.");
                state.Items.Clear();
            });
            Check(store.CapacityRejected == 1 && store.Pending == capacity, "Memory queue rejected/count mismatch.");
        }
        finally { backend.Resume.TrySetResult(true); }

        ct.ThrowIfCancellationRequested();
        Check(store.Flush(30000) && store.Pending == 0 && !store.IsFaulted && store.Dropped == 0, "Memory drain failed.");
        Check(backend.Values.Count == capacity, "Memory save count mismatch.");
        for (ulong i = 2; i <= capacity; ++i)
            Check(backend.Values.TryGetValue(i, out uint value) && value == 2, "Latest independent snapshot lost.");
        Check(store.Enqueue(Snapshot(capacity + 1, 3)), "Capacity not reusable.");
        Check(store.Flush(30000) && store.Pending == 0, "Second memory drain failed.");
        return new("memory-save", capacity * 2L + 1, watch.Elapsed.TotalMilliseconds,
            new() { ["capacity"] = capacity, ["rejected"] = store.CapacityRejected,
                ["saved"] = store.Saved, ["dropped"] = store.Dropped, ["pending"] = store.Pending });
    }

    public static async Task<WorkResult> RunJournalAsync(int count, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var backend = new Backend(outageOnce: true);
        var dir = Directory.CreateTempSubdirectory("GS01CH-journal-");
        string path = Path.Combine(dir.FullName, "players.journal");
        var tasks = new List<Task<bool>>(count);
        try
        {
            long rejected, saved, flushes, resets, maxQueueWait;
            int peak;
            using (var store = new WriteBehindPlayerStore(backend, journalPath: path,
                ownedQueueCapacity: count - 1, journalOutageRetries: 2, journalRetryBackoffMs: 1))
            {
                try
                {
                    tasks.Add(store.EnqueueJournalAsync(Snapshot(1, 1), ct));
                    await backend.Entered.Task.WaitAsync(StepTimeout, ct);
                    // One in flight and count-1 waiters. No requests complete before DB resolves.
                    for (int i = 2; i <= count; ++i)
                    {
                        var state = Snapshot((ulong)i, (uint)i);
                        tasks.Add(store.EnqueueJournalAsync(state, ct));
                        state.Items.Clear();
                    }
                    Check(store.AsyncJournalPending == count && store.JournalQueuePeakPending == count, "Journal admission/peak count mismatch.");
                    Check(!await store.EnqueueJournalAsync(Snapshot((ulong)count + 1, 1), ct),
                        "Full journal queue accepted extra request.");
                    Check(store.CapacityRejected == 1 && tasks.All(t => !t.IsCompleted), "Wrong completion/cap accounting.");
                }
                finally { backend.Resume.TrySetResult(true); }

                bool[] results = await Task.WhenAll(tasks).WaitAsync(ct);
                Check(results.All(x => x), "Journal save failed after injected circuit recovery.");
                Check(store.Flush(30000) && store.Pending == 0 && store.AsyncJournalPending == 0 &&
                    !store.IsFaulted && store.JournalFailedRequests == 0, "Journal drain failed.");
                Check(backend.Order.SequenceEqual(Enumerable.Range(1, count).Select(i => (ulong)i)), "FIFO save order/duplicate mismatch.");
                Check(backend.Attempts == count + 1 && backend.Values.Count == count, "Retry count mismatch.");
                for (int i = 1; i <= count; ++i)
                    Check(backend.Values.TryGetValue((ulong)i, out uint v) && v == (uint)i, "Serialized snapshot mismatch.");
                rejected = store.CapacityRejected;
                saved = store.Saved;
                flushes = store.JournalDurableFlushes;
                resets = store.JournalDrainedResets;
                peak = store.JournalQueuePeakPending;
                maxQueueWait = store.JournalMaxQueueWaitMs;
                // No recovery or compaction in this small fresh-file workload.
                Check(flushes == 2 * saved + resets, "Unexpected durable flush accounting.");
            }
            // Restart with the same drained journal; no old request should replay again.
            using (var reopened = new WriteBehindPlayerStore(backend, journalPath: path))
            {
                Check(reopened.Pending == 0 && reopened.Saved == 0 && backend.Attempts == count + 1,
                    "Drained journal unexpectedly replayed after reopen.");
            }
            Check(new FileInfo(path).Length == 0, "Drained journal file not reset.");
            return new("journal-save", count, watch.Elapsed.TotalMilliseconds, new()
            { ["capacity"] = count - 1, ["rejected"] = rejected, ["saved"] = saved,
              ["backendAttempts"] = backend.Attempts, ["pending"] = 0, ["journalFileBytes"] = 0,
              ["durableFlushesBeforeDispose"] = flushes, ["drainedResetsBeforeDispose"] = resets,
              ["peakPending"] = peak, ["maxQueueWaitMs"] = maxQueueWait });
        }
        finally { dir.Delete(true); }
    }
}
