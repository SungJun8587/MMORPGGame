using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DBJournalRecoveryTests
{
    private static PlayerState State(ulong id = 1, uint count = 7, ulong revision = 0)
    {
        var state = new PlayerState { CharId = id, Level = 5, Interim = true, OwnershipEpoch = revision == 0 ? 0UL : 1UL, SaveRevision = revision };
        state.Items.Add(new(1, count));
        return state;
    }

    // Deterministic fake receipt transaction. No DB or OS failure simulation is
    // implied by this model; integration tests exercise the actual SQL transaction.
    private sealed class ReceiptStore : IPlayerStore, IJournaledPlayerSaveStore
    {
        public readonly Dictionary<Guid, byte[]> Receipts = new();
        public readonly Dictionary<ulong, PlayerState> Data = new();
        public readonly List<(Guid Id, bool AllowApply)> Attempts = new();
        public int Applied, Cleaned;
        public bool FailAfterCommit, FailBeforeCommit, FailCleanup, FailSchema;
        public Task VerifyJournalStoreAsync(CancellationToken ct)
        {
            if (FailSchema) throw new InvalidOperationException("missing receipt schema");
            return Task.CompletedTask;
        }
        public Task<PlayerState?> LoadAsync(ulong charId, CancellationToken ct)
            => Task.FromResult(Data.TryGetValue(charId, out var state) ? PlayerStateCopy.Clone(state) : null);
        public Task SaveAsync(PlayerState state, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlayerSaveResult> SaveJournaledAsync(Guid id, PlayerState state, Guid transfer, bool release, bool allowApply, CancellationToken ct)
        {
            Attempts.Add((id, allowApply));
            byte[] hash = PlayerJournalRecord.ComputeReceiptHash(state, transfer, release);
            if (Receipts.TryGetValue(id, out byte[]? stored))
                return Task.FromResult(PlayerSavePayloadHash.Matches(stored, hash) ? PlayerSaveResult.DuplicateOperation : PlayerSaveResult.ConflictingVersion);
            if (!allowApply) return Task.FromResult(PlayerSaveResult.UnverifiedVersion);
            if (FailBeforeCommit)
            {
                FailBeforeCommit = false;
                throw new JournalSaveRetryException(true, new IOException("simulated loss before commit result"));
            }
            Data[state.CharId] = PlayerStateCopy.Clone(state);
            Receipts[id] = hash;
            Applied++;
            if (FailAfterCommit)
            {
                FailAfterCommit = false;
                throw new JournalSaveRetryException(true, new IOException("simulated lost commit response"));
            }
            return Task.FromResult(PlayerSaveResult.Applied);
        }

        public Task ForgetJournalReceiptAsync(Guid id, CancellationToken ct)
        {
            if (FailCleanup) throw new IOException("simulated cleanup error");
            Receipts.Remove(id);
            Cleaned++;
            return Task.CompletedTask;
        }
    }

    private static string Journal(DirectoryInfo dir) => Path.Combine(dir.FullName, "player.journal");
    private static void Add(string path, Guid id, PlayerState state, bool receipt = true)
    {
        using var journal = new DurableOperationJournal(path);
        journal.Enqueue(id, PlayerJournalRecord.Encode(state, Guid.Empty, false, receipt));
    }

    [Fact]
    public async Task CommitResponseLostReusesSameOperationAndDoesNotWriteTwice()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore { FailAfterCommit = true };
            using var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir), journalRetryBackoffMs: 1);
            Assert.True(await store.EnqueueJournalAsync(State()).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, backend.Applied);
            Assert.Equal(2, backend.Attempts.Count);
            Assert.Equal(backend.Attempts[0].Id, backend.Attempts[1].Id);
            Assert.True(backend.Attempts[0].AllowApply);
            Assert.False(backend.Attempts[1].AllowApply); // legacy retry must use proof only
            Assert.Equal(1L, store.JournalReplayRetries);
            Assert.Equal(1, backend.Cleaned);
            Assert.Empty(backend.Receipts);
            Assert.Equal(0, store.JournalDurablePending);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RestartAfterRetryBudgetExhaustionRetiresOriginalCommittedOperation()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore { FailAfterCommit = true };
            using (var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir), journalOutageRetries: 0))
            {
                Assert.False(await store.EnqueueJournalAsync(State()).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(store.IsFaulted);
                Assert.Equal(1, store.JournalDurablePending);
                Assert.Single(backend.Receipts);
            }
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: Journal(dir));
            Assert.Equal(1, backend.Applied);
            Assert.Equal(backend.Attempts[0].Id, backend.Attempts[1].Id);
            Assert.False(backend.Attempts[1].AllowApply);
            Assert.Equal(1, backend.Cleaned);
            Assert.Equal(0, reopened.JournalDurablePending);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task VersionedOperationCanRetryWhenNoCommitReceiptExists()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore { FailBeforeCommit = true };
            using var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir), journalRetryBackoffMs: 1);
            Assert.True(await store.EnqueueJournalAsync(State(revision: 1)).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, backend.Applied);
            Assert.Equal(2, backend.Attempts.Count);
            Assert.Equal(backend.Attempts[0].Id, backend.Attempts[1].Id);
            Assert.True(backend.Attempts[1].AllowApply);
            Assert.Equal(0, store.JournalDurablePending);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task UnknownLegacyWithoutReceiptDoesNotReapplyAndHeadSurvives()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore { FailBeforeCommit = true };
            using (var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir), journalRetryBackoffMs: 1))
            {
                Assert.False(await store.EnqueueJournalAsync(State()).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(store.IsFaulted);
                Assert.Equal(1, store.JournalDurablePending);
                Assert.Equal(0, backend.Applied);
                Assert.False(backend.Attempts[1].AllowApply);
            }
            using var journal = new DurableOperationJournal(Journal(dir));
            Assert.Equal(1, journal.PendingCount);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RestartWithMatchingReceiptDoesNotOverwriteNewerLegacyState()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore();
            Guid id = Guid.NewGuid();
            PlayerState original = State();
            Add(Journal(dir), id, original);
            Assert.Equal(PlayerSaveResult.Applied, await backend.SaveJournaledAsync(id, original, Guid.Empty, false, true, default));
            backend.Data[1] = State(count: 99); // other newer state, no version fence
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: Journal(dir));
            Assert.Equal(99u, backend.Data[1].Items.Single().Value);
            Assert.Equal(1, backend.Applied);
            Assert.False(backend.Attempts.Last().AllowApply);
            Assert.Equal(id, backend.Attempts.Last().Id);
            Assert.Equal(0, reopened.JournalDurablePending);
            Assert.Equal(1, backend.Cleaned);
            Assert.Equal(1L, reopened.Saved);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestartWithoutLegacyProofPreservesHeadAndDoesNotSkipLaterEntries(bool newEnvelope)
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            string path = Journal(dir);
            var backend = new ReceiptStore();
            Guid blocked = Guid.NewGuid();
            Add(path, blocked, State(), newEnvelope);
            Add(path, Guid.NewGuid(), State(id: 2, revision: 1));
            byte[] before = File.ReadAllBytes(path);
            Assert.ThrowsAny<Exception>(() => new WriteBehindPlayerStore(backend, journalPath: path));
            Assert.Equal(0, backend.Applied);
            Assert.Equal(before, File.ReadAllBytes(path)); // no ACK or skipped entry
            using var journal = new DurableOperationJournal(path);
            Assert.Equal(2, journal.PendingCount);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task VersionedRestartCanReplayUncommittedOperationAndCleanupReceipt()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore();
            Guid id = Guid.NewGuid();
            Add(Journal(dir), id, State(revision: 1));
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: Journal(dir));
            Assert.Equal(1, backend.Applied);
            Assert.Equal((id, true), backend.Attempts.Single());
            Assert.Equal(1, backend.Cleaned);
            Assert.Equal(0, reopened.JournalDurablePending);
            Assert.True(await reopened.EnqueueJournalAsync(State(revision: 2)));
            Assert.Equal(2, backend.Applied);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ReceiptCleanupFailureDoesNotUndoConfirmedWrite()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore { FailCleanup = true };
            using (var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir)))
            {
                Assert.True(await store.EnqueueJournalAsync(State()).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(0, store.JournalDurablePending);
                Assert.Equal(1L, store.JournalReceiptCleanupFailures);
                Assert.False(store.IsFaulted);
                Assert.Single(backend.Receipts);
            }
            using var reopened = new WriteBehindPlayerStore(backend, journalPath: Journal(dir));
            Assert.Equal(1, backend.Applied);
            Assert.Equal(0L, reopened.Saved);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ConflictingOperationIdNeverAcknowledgesOrSkips()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            var backend = new ReceiptStore();
            Guid id = Guid.NewGuid();
            Assert.Equal(PlayerSaveResult.Applied, await backend.SaveJournaledAsync(id, State(), Guid.Empty, false, true, default));
            Add(Journal(dir), id, State(count: 42));
            byte[] before = File.ReadAllBytes(Journal(dir));
            Assert.Throws<InvalidOperationException>(() => new WriteBehindPlayerStore(backend, journalPath: Journal(dir)));
            Assert.Equal(before, File.ReadAllBytes(Journal(dir)));
            Assert.Equal(7u, backend.Data[1].Items.Single().Value);
            Assert.Single(backend.Receipts);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EnvelopeAndHashBindTransferReleaseAndFullLegacyPayload()
    {
        var state = State(revision: 1);
        Guid transfer = Guid.NewGuid();
        var record = PlayerJournalRecord.Decode(PlayerJournalRecord.Encode(state, transfer, false, true));
        Assert.True(record.RequiresReceipt);
        Assert.Equal(transfer, record.TransferId);
        Assert.False(record.Release);
        Assert.Equal(PlayerJournalRecord.ComputeReceiptHash(state, transfer, false),
            PlayerJournalRecord.ComputeReceiptHash(record.State, record.TransferId, record.Release));
        Assert.False(PlayerSavePayloadHash.Matches(PlayerJournalRecord.ComputeReceiptHash(state, transfer, false),
            PlayerJournalRecord.ComputeReceiptHash(state, Guid.NewGuid(), false)));
        var legacy = State();
        for (int i = 0; i < PlayerState.MaxItems; i++) legacy.Items.Add(new((uint)i + 2, 1));
        Assert.Throws<InvalidDataException>(() => PlayerJournalRecord.Encode(legacy, Guid.Empty, false, true));
    }

    [Fact]
    public void SchemaCheckAndLoneCompactionFailClosed()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            string path = Journal(dir);
            var backend = new ReceiptStore { FailSchema = true };
            Add(path, Guid.NewGuid(), State(revision: 1));
            byte[] before = File.ReadAllBytes(path);
            Assert.Throws<InvalidOperationException>(() => new WriteBehindPlayerStore(backend, journalPath: path));
            Assert.Equal(before, File.ReadAllBytes(path));
            File.Move(path, path + ".compact");
            Assert.Throws<InvalidDataException>(() => new DurableOperationJournal(path));
            Assert.False(File.Exists(path));
            Assert.Equal(before, File.ReadAllBytes(path + ".compact"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void TornTailRecoveryReportsExactRemovedBytes()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DB-");
        try
        {
            string path = Journal(dir);
            Add(path, Guid.NewGuid(), State(revision: 1));
            using (var stream = new FileStream(path, FileMode.Append)) stream.Write(new byte[] { 17, 0 });
            using var journal = new DurableOperationJournal(path);
            Assert.Equal(2L, journal.RecoveredTailBytes);
            Assert.Equal(1, journal.PendingCount);
        }
        finally { dir.Delete(true); }
    }
}
