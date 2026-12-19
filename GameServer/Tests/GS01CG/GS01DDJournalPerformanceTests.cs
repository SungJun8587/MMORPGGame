using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DDJournalPerformanceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static PlayerState State(ulong id, bool versioned = true) => new()
    {
        CharId = id, Level = 5, Interim = true,
        OwnershipEpoch = versioned ? 1UL : 0UL, SaveRevision = versioned ? 1UL : 0UL
    };

    private sealed class BatchReceiptStore : IPlayerStore, IJournaledPlayerSaveStore, IJournalReceiptBatchCleanupStore
    {
        public readonly List<Guid> Attempts = new();
        public readonly List<Guid> Singles = new();
        public readonly List<Guid[]> Batches = new();
        public readonly Dictionary<Guid, byte[]> Receipts = new();
        public Guid RejectId;
        public bool FailBatches;
        public Task VerifyJournalStoreAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct) => Task.FromResult<PlayerState?>(null);
        public Task SaveAsync(PlayerState state, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => throw new NotSupportedException();

        public Task<PlayerSaveResult> SaveJournaledAsync(Guid id, PlayerState state, Guid transferId, bool release, bool allowApply, CancellationToken ct)
        {
            Attempts.Add(id);
            if (id == RejectId) return Task.FromResult(PlayerSaveResult.ConflictingVersion);
            byte[] hash = PlayerJournalRecord.ComputeReceiptHash(state, transferId, release);
            if (Receipts.TryGetValue(id, out byte[]? stored))
                return Task.FromResult(PlayerSavePayloadHash.Matches(stored, hash) ? PlayerSaveResult.DuplicateOperation : PlayerSaveResult.ConflictingVersion);
            if (!allowApply) return Task.FromResult(PlayerSaveResult.UnverifiedVersion);
            Receipts.Add(id, hash);
            return Task.FromResult(PlayerSaveResult.Applied);
        }

        public Task ForgetJournalReceiptAsync(Guid id, CancellationToken ct)
        {
            Singles.Add(id);
            Receipts.Remove(id);
            return Task.CompletedTask;
        }

        public Task ForgetJournalReceiptsAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
        {
            Batches.Add(ids.ToArray());
            if (FailBatches) throw new IOException("simulated cleanup failure");
            foreach (Guid id in ids) Receipts.Remove(id);
            return Task.CompletedTask;
        }
    }

    private static Guid[] AddPending(string path, int count)
    {
        using var journal = new DurableOperationJournal(path);
        var ids = new Guid[count];
        for (int i = 0; i < count; ++i)
        {
            ids[i] = Guid.NewGuid();
            journal.Enqueue(ids[i], PlayerJournalRecord.Encode(State((ulong)i + 1), Guid.Empty, false, true));
        }
        return ids;
    }

    [Fact]
    public async Task EmptyResetAndRetainedAckDoNotFlushAgain()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-core-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            using (var journal = new DurableOperationJournal(path))
            {
                Assert.True(journal.TryResetDrained());
                Assert.Equal(0L, journal.DurableFlushes);
                journal.Enqueue(Guid.NewGuid(), new byte[] { 7 });
                Assert.False(journal.TryResetDrained(0));
                Assert.True(await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
                Assert.Equal(2L, journal.DurableFlushes);
                Assert.False(journal.TryResetDrained(1024));
                Assert.Equal(2L, journal.DurableFlushes);
                Assert.Equal(0L, journal.DrainedResets);
            }
            Assert.True(new FileInfo(path).Length > 0);
            using var reopened = new DurableOperationJournal(path);
            Assert.Equal(0, reopened.PendingCount);
            Assert.False(await reopened.ReplayOneAsync((_, _, _) => throw new InvalidOperationException("completed operation replayed")));
            Assert.True(reopened.TryResetDrained());
            Assert.Equal(1L, reopened.DurableFlushes);
            Assert.Equal(1L, reopened.DrainedResets);
            Assert.Equal(0L, new FileInfo(path).Length);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task PositiveResetThresholdReclaimsOnlyAfterCrossing()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-reset-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            using var journal = new DurableOperationJournal(path);
            // Each one-byte operation and its ACK account for 107 bytes.
            journal.Enqueue(Guid.NewGuid(), new byte[] { 1 });
            Assert.True(await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
            Assert.False(journal.TryResetDrained(214));
            journal.Enqueue(Guid.NewGuid(), new byte[] { 2 });
            Assert.False(journal.TryResetDrained(214)); // pending, despite future size
            Assert.True(await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
            Assert.True(journal.TryResetDrained(214));
            Assert.Equal(5L, journal.DurableFlushes);
            Assert.Equal(1L, journal.DrainedResets);
            Assert.Equal(0L, new FileInfo(path).Length);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RetainedCompletedPrefixDoesNotHideFirstPendingEntry()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-prefix-");
        string path = Path.Combine(dir.FullName, "journal");
        Guid done = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        try
        {
            using (var journal = new DurableOperationJournal(path))
            {
                journal.Enqueue(done, new byte[] { 1 });
                Assert.True(await journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
                Assert.False(journal.TryResetDrained(1024));
                journal.Enqueue(first, new byte[] { 2 });
                journal.Enqueue(second, new byte[] { 3 });
                Assert.False(journal.TryResetDrained(0));
            }
            using var reopened = new DurableOperationJournal(path);
            var seen = new List<Guid>();
            while (await reopened.ReplayOneAsync((id, _, _) => { seen.Add(id); return Task.CompletedTask; })) { }
            Assert.Equal(new[] { first, second }, seen.ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(0, 30L, 10L)]
    [InlineData(1048576, 20L, 0L)]
    public async Task LiveSaveStillCommitsAndAcksEachRequest(int threshold, long flushes, long resets)
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-live-");
        string path = Path.Combine(dir.FullName, "journal");
        var backend = new BatchReceiptStore();
        try
        {
            using (var store = new WriteBehindPlayerStore(backend, journalPath: path, journalResetThresholdBytes: threshold))
            {
                for (ulong i = 1; i <= 10; ++i)
                    Assert.True(await store.EnqueueJournalAsync(State(i, false)).WaitAsync(Timeout));
                Assert.Equal(10L, store.Saved);
                Assert.Equal(flushes, store.JournalDurableFlushes);
                Assert.Equal(resets, store.JournalDrainedResets);
                Assert.Equal(10L, store.JournalReceiptCleanupCalls);
                Assert.Empty(backend.Batches);
                Assert.Empty(backend.Receipts);
                Assert.Equal(1, store.JournalQueuePeakPending);
                Assert.True(store.Flush(10000));
            }
            Assert.Equal(0L, new FileInfo(path).Length);
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: path);
            Assert.Equal(0L, reopened.Saved);
            Assert.Equal(10, backend.Attempts.Count);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StartupGroupsCleanupAndFlushesRemainderWithoutGroupingAcks()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-batch-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid[] ids = AddPending(path, 5);
            var backend = new BatchReceiptStore();
            using var store = new WriteBehindPlayerStore(backend, journalPath: path, journalRecoveryReceiptBatchSize: 2);
            Assert.Equal(ids, backend.Attempts.ToArray());
            Assert.Equal(ids, backend.Batches.SelectMany(x => x).ToArray());
            Assert.Equal(new[] { 2, 2, 1 }, backend.Batches.Select(x => x.Length).ToArray());
            Assert.Empty(backend.Singles);
            Assert.Empty(backend.Receipts);
            Assert.Equal(5L, store.Saved);
            Assert.Equal(6L, store.JournalDurableFlushes); // five ACKs plus one reset
            Assert.Equal(1L, store.JournalDrainedResets);
            Assert.Equal(3L, store.JournalReceiptCleanupCalls);
            Assert.Equal(3L, store.JournalReceiptCleanupBatches);
            Assert.Equal(0, store.JournalDurablePending);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task BlockedHeadRetainsPendingReceiptsAndCleansOnlyAckedPrefix()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-blocked-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid[] ids = AddPending(path, 5);
            var backend = new BatchReceiptStore { RejectId = ids[2] };
            // A later committed receipt must not be removed just because an
            // earlier record succeeded. The third record blocks recovery.
            backend.Receipts.Add(ids[3], PlayerJournalRecord.ComputeReceiptHash(State(4), Guid.Empty, false));
            Assert.Throws<InvalidOperationException>(() => new WriteBehindPlayerStore(backend, journalPath: path));
            Assert.Equal(ids.Take(3).ToArray(), backend.Attempts.ToArray());
            Assert.Equal(ids.Take(2).ToArray(), Assert.Single(backend.Batches));
            Assert.Equal(ids[3], Assert.Single(backend.Receipts).Key);
            using var journal = new DurableOperationJournal(path);
            Assert.Equal(3, journal.PendingCount);
            var seen = new List<Guid>();
            while (await journal.ReplayOneAsync((id, _, _) => { seen.Add(id); return Task.CompletedTask; })) { }
            Assert.Equal(ids.Skip(2).ToArray(), seen.ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CleanupBatchFailureDoesNotResurrectDurablyAckedRecords()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-failed-cleanup-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid[] ids = AddPending(path, 3);
            var backend = new BatchReceiptStore { FailBatches = true };
            using (var store = new WriteBehindPlayerStore(backend, journalPath: path, journalRecoveryReceiptBatchSize: 2))
            {
                Assert.False(store.IsFaulted);
                Assert.Equal(0, store.JournalDurablePending);
                Assert.Equal(3L, store.JournalReceiptCleanupFailures);
                Assert.Equal(2L, store.JournalReceiptCleanupCalls);
                Assert.All(ids, id => Assert.True(backend.Receipts.ContainsKey(id)));
            }
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: path);
            Assert.Equal(0L, reopened.Saved);
            Assert.Equal(ids, backend.Attempts.ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void BatchSizeOnePreservesSingleCleanupCompatibility()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DD-single-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid[] ids = AddPending(path, 3);
            var backend = new BatchReceiptStore();
            using var store = new WriteBehindPlayerStore(backend, journalPath: path, journalRecoveryReceiptBatchSize: 1);
            Assert.Equal(ids, backend.Singles.ToArray());
            Assert.Empty(backend.Batches);
            Assert.Equal(3L, store.JournalReceiptCleanupCalls);
            Assert.Equal(0L, store.JournalReceiptCleanupBatches);
        }
        finally { dir.Delete(true); }
    }
}
