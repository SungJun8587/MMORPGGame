using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DEJournalConcurrencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static PlayerState State(ulong id)
    {
        var state = new PlayerState { CharId = id, Level = 5, Interim = true, OwnershipEpoch = 1, SaveRevision = 1 };
        state.Items.Add(new(1, (uint)id));
        return state;
    }

    private sealed record Commit(Guid OperationId, ulong CharId, uint Amount);
    private sealed record Submission(ulong CharId, Task<bool> Completion);

    private sealed class GatedStore : IPlayerStore, IJournaledPlayerSaveStore, IDisposable
    {
        internal readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<Commit> Commits = new();
        internal readonly ConcurrentQueue<Guid> Cleanups = new();
        internal int Attempts;
        internal bool FailFirstAfterCommit;

        public Task VerifyJournalStoreAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct) => Task.FromResult<PlayerState?>(null);
        public Task SaveAsync(PlayerState state, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => throw new NotSupportedException();

        public async Task<PlayerSaveResult> SaveJournaledAsync(Guid id, PlayerState state, Guid transferId,
            bool release, bool allowApply, CancellationToken ct)
        {
            int attempt = Interlocked.Increment(ref Attempts);
            if (attempt == 1)
            {
                Entered.TrySetResult(true);
                await Release.Task.WaitAsync(Timeout, ct).ConfigureAwait(false);
            }
            if (!allowApply) throw new InvalidOperationException("Unexpected proof-only call in live-only fixture.");
            Commits.Enqueue(new Commit(id, state.CharId, state.Items.Single().Value));
            if (attempt == 1 && FailFirstAfterCommit)
                throw new JournalSaveRetryException(true, new IOException("injected lost commit response"));
            return PlayerSaveResult.Applied;
        }

        public Task ForgetJournalReceiptAsync(Guid id, CancellationToken ct)
        {
            Cleanups.Enqueue(id);
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed.TrySetResult(true);
    }

    [Fact]
    public async Task ConcurrentAdmissionCannotOverrunChannelLimitOrLoseAcceptedSnapshots()
    {
        const int capacity = 8;
        const int contenders = 32;
        var dir = Directory.CreateTempSubdirectory("GS01DE-admit-");
        var backend = new GatedStore();
        try
        {
            using var store = new WriteBehindPlayerStore(backend, journalPath: Path.Combine(dir.FullName, "journal"),
                ownedQueueCapacity: capacity);
            using var cts = new CancellationTokenSource();
            Task<bool> first = store.EnqueueJournalAsync(State(1));
            Submission[] submissions = Array.Empty<Submission>();
            Submission[] admitted = Array.Empty<Submission>();
            try
            {
                await backend.Entered.Task.WaitAsync(Timeout);
                // First operation is held in the DB; all other producers race for
                // a bounded channel slot. Keep completion Tasks separate from admission.
                submissions = await Task.WhenAll(Enumerable.Range(2, contenders).Select(i => Task.Run(() =>
                {
                    var state = State((ulong)i);
                    Task<bool> completion = store.EnqueueJournalAsync(state, cts.Token);
                    state.Items.Clear();
                    return new Submission((ulong)i, completion);
                }))).WaitAsync(Timeout);
                admitted = submissions.Where(s => !s.Completion.IsCompleted).ToArray();
                var rejected = submissions.Where(s => s.Completion.IsCompleted).ToArray();
                Assert.Equal(capacity, admitted.Length);
                Assert.Equal(contenders - capacity, rejected.Length);
                foreach (var item in rejected) Assert.False(await item.Completion);
                Assert.Equal(capacity + 1, store.AsyncJournalPending);
                Assert.Equal(capacity + 1, store.JournalQueuePeakPending);
                Assert.Equal(1, store.JournalDurablePending);
                Assert.Equal((long)(contenders - capacity), store.CapacityRejected);
                cts.Cancel(); // cancellation is admission-only, not a rollback
                Assert.All(admitted, s => Assert.False(s.Completion.IsCompleted));
            }
            finally { backend.Release.TrySetResult(true); }
            Assert.True(await first.WaitAsync(Timeout));
            Assert.All(await Task.WhenAll(admitted.Select(s => s.Completion)).WaitAsync(Timeout), result => Assert.True(result));
            Assert.True(store.Flush(10000));
            Assert.Equal(capacity + 1, backend.Commits.Count);
            Assert.Equal(admitted.Select(s => s.CharId).Append(1UL).OrderBy(x => x).ToArray(),
                backend.Commits.Select(s => s.CharId).OrderBy(x => x).ToArray());
            Assert.All(backend.Commits, c => Assert.Equal((uint)c.CharId, c.Amount));
            Assert.Equal(capacity + 1, backend.Commits.Select(c => c.OperationId).Distinct().Count());
            Assert.Equal(backend.Commits.Select(c => c.OperationId).ToArray(), backend.Cleanups.ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task TimedOutDisposalDefersJournalAndBackendDisposalUntilAcceptedQueueDrains()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-dispose-");
        string path = Path.Combine(dir.FullName, "journal");
        var backend = new GatedStore();
        bool created = false;
        try
        {
            using var store = new WriteBehindPlayerStore(backend, journalPath: path, shutdownTimeoutMs: 0, ownedQueueCapacity: 1);
            created = true;
            Task<bool> first = store.EnqueueJournalAsync(State(1));
            Task<bool>? second = null;
            try
            {
                await backend.Entered.Task.WaitAsync(Timeout);
                second = store.EnqueueJournalAsync(State(2));
                Assert.Equal(2, store.AsyncJournalPending);
                store.Dispose(); // returns while the first DB operation is gated
                Assert.False(backend.Disposed.Task.IsCompleted);
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
                Assert.False(await store.EnqueueJournalAsync(State(3)).WaitAsync(Timeout));
                Assert.False(store.Flush(0));
                Assert.Throws<IOException>(() => new DurableOperationJournal(path));
            }
            finally { backend.Release.TrySetResult(true); }
            Assert.True(await first.WaitAsync(Timeout));
            Assert.True(await second!.WaitAsync(Timeout));
            await backend.Disposed.Task.WaitAsync(Timeout);
            Assert.Equal(new ulong[] { 1, 2 }, backend.Commits.Select(c => c.CharId).ToArray());
            using var reopened = new DurableOperationJournal(path);
            Assert.Equal(0, reopened.PendingCount);
        }
        finally
        {
            backend.Release.TrySetResult(true);
            // On assertion failure, do not delete a fixture whose deferred
            // disposal might still have a live writer.
            if (created) await backend.Disposed.Task.WaitAsync(Timeout);
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task ObserverReentryAndObserverFailureCannotInvalidateConfirmedSave()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-observer-");
        var backend = new GatedStore();
        try
        {
            using var store = new WriteBehindPlayerStore(backend, journalPath: Path.Combine(dir.FullName, "journal"));
            var errors = new ConcurrentQueue<Exception?>();
            var hashes = new ConcurrentQueue<string>();
            int nextObserverCalls = 0;
            store.SaveCommitted += _ =>
            {
                // Record exceptions outside xUnit assertions: observer exceptions
                // are intentionally swallowed by the production implementation.
                errors.Enqueue(Record.Exception(() => { store.Flush(0); }));
                errors.Enqueue(Record.Exception(() => { store.Enqueue(State(2)); }));
                errors.Enqueue(Record.Exception(store.Dispose));
                throw new InvalidOperationException("test observer failure");
            };
            store.SaveCommitted += _ => Interlocked.Increment(ref nextObserverCalls);
            store.SaveCommittedWithPayload += (_, hash) => hashes.Enqueue(hash);
            Task<bool> completion = store.EnqueueJournalAsync(State(1));
            try
            {
                await backend.Entered.Task.WaitAsync(Timeout);
                Assert.Empty(errors);
                Assert.Empty(hashes);
                Assert.False(completion.IsCompleted);
            }
            finally { backend.Release.TrySetResult(true); }

            Assert.True(await completion.WaitAsync(Timeout));
            Assert.Equal(3, errors.Count);
            Assert.All(errors, error => Assert.IsType<InvalidOperationException>(error));
            Assert.Equal(1, nextObserverCalls);
            Assert.Equal(Convert.ToHexString(PlayerSavePayloadHash.Compute(State(1))), Assert.Single(hashes));
            Assert.Single(backend.Commits);
            Assert.Single(backend.Cleanups);
            Assert.False(store.IsFaulted);
            Assert.True(store.Flush(10000));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task UncertainHeadBlocksLaterQueuedRequestWithoutAcknowledgingEither()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-fault-");
        string path = Path.Combine(dir.FullName, "journal");
        var backend = new GatedStore { FailFirstAfterCommit = true };
        try
        {
            using (var store = new WriteBehindPlayerStore(backend, journalPath: path, journalOutageRetries: 0))
            {
                Task<bool> first = store.EnqueueJournalAsync(State(1));
                Task<bool>? second = null;
                try
                {
                    await backend.Entered.Task.WaitAsync(Timeout);
                    second = store.EnqueueJournalAsync(State(2));
                    Assert.False(second.IsCompleted);
                    Assert.Equal(2, store.AsyncJournalPending);
                }
                finally { backend.Release.TrySetResult(true); }
                Assert.False(await first.WaitAsync(Timeout));
                Assert.False(await second!.WaitAsync(Timeout));
                Assert.True(store.IsFaulted);
                Assert.Equal(1, store.JournalDurablePending);
                Assert.Equal(0L, store.Saved);
                Assert.Equal(2L, store.JournalFailedRequests);
                Assert.Empty(backend.Cleanups);
                Assert.False(await store.EnqueueJournalAsync(State(3)).WaitAsync(Timeout));
            }
            Commit committed = Assert.Single(backend.Commits);
            Assert.Equal(1UL, committed.CharId);
            using var inspection = new DurableJournalInspection(path);
            Assert.True(inspection.IsCompleteAuthoritative);
            Assert.Equal(1, inspection.EnqueuedCount);
            Assert.Equal(0, inspection.AckedCount);
            var pending = Assert.Single(inspection.Pending);
            Assert.Equal(committed.OperationId, pending.OperationId);
            Assert.Equal(1UL, PlayerJournalRecord.Decode(inspection.ReadPendingPayload(pending)).State.CharId);
        }
        finally { dir.Delete(true); }
    }

    private sealed class ProofOnlyFixture(Guid expectedId, PlayerState committed) : IPlayerStore, IJournaledPlayerSaveStore
    {
        private readonly byte[] _hash = PlayerJournalRecord.ComputeReceiptHash(committed, Guid.Empty, false);
        internal readonly List<(Guid Id, bool AllowApply)> Attempts = new();
        internal readonly List<Guid> Cleanups = new();
        public Task VerifyJournalStoreAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct) => Task.FromResult<PlayerState?>(null);
        public Task SaveAsync(PlayerState state, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlayerSaveResult> SaveJournaledAsync(Guid id, PlayerState state, Guid transferId, bool release,
            bool allowApply, CancellationToken ct)
        {
            Attempts.Add((id, allowApply));
            bool matching = id == expectedId && PlayerSavePayloadHash.Matches(_hash,
                PlayerJournalRecord.ComputeReceiptHash(state, transferId, release));
            return Task.FromResult(matching ? PlayerSaveResult.DuplicateOperation : PlayerSaveResult.ConflictingVersion);
        }
        public Task ForgetJournalReceiptAsync(Guid id, CancellationToken ct)
        {
            Cleanups.Add(id);
            return Task.CompletedTask;
        }
    }

    private static byte[] AckFrame(Guid id)
    {
        byte[] frame = new byte[53];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), 17);
        frame[4] = 2;
        id.TryWriteBytes(frame.AsSpan(5, 16));
        SHA256.HashData(frame.AsSpan(4, 17), frame.AsSpan(21, 32));
        return frame;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(19)]
    [InlineData(52)]
    public void TornAckRequiresHistoricalProofAndNeverReappliesLegacySnapshot(int writtenBytes)
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-torn-ack-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid id = Guid.NewGuid();
            var state = State(1);
            state.OwnershipEpoch = state.SaveRevision = 0;
            using (var journal = new DurableOperationJournal(path))
                journal.Enqueue(id, PlayerJournalRecord.Encode(state, Guid.Empty, false, true));
            var backend = new ProofOnlyFixture(id, state);
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(AckFrame(id).AsSpan(0, writtenBytes));
                stream.Flush(true);
            }
            using (var inspection = new DurableJournalInspection(path))
            {
                Assert.Equal(JournalInspectionStatus.IncompleteTail, inspection.Status);
                Assert.Equal(id, Assert.Single(inspection.Pending).OperationId);
                Assert.Equal(0, inspection.AckedCount);
            }
            using var recovered = new WriteBehindPlayerStore(backend, journalPath: path);
            Assert.Equal((long)writtenBytes, recovered.JournalRecoveredTailBytes);
            Assert.Equal(1L, recovered.Saved);
            Assert.Equal(0, recovered.JournalDurablePending);
            Assert.Equal((id, false), Assert.Single(backend.Attempts));
            Assert.Equal(id, Assert.Single(backend.Cleanups));
            Assert.Equal(0L, new FileInfo(path).Length);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CompleteButCorruptAckFailsClosedEvenWithExactReceipt()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-bad-ack-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Guid id = Guid.NewGuid();
            var state = State(1);
            using (var journal = new DurableOperationJournal(path))
                journal.Enqueue(id, PlayerJournalRecord.Encode(state, Guid.Empty, false, true));
            var backend = new ProofOnlyFixture(id, state);
            byte[] ack = AckFrame(id);
            ack[^1] ^= 1;
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(ack);
                stream.Flush(true);
            }
            byte[] before = File.ReadAllBytes(path);
            Assert.Throws<InvalidDataException>(() => new WriteBehindPlayerStore(backend, journalPath: path));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(backend.Attempts);
            Assert.Empty(backend.Cleanups);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentReplayAndDisposalAreRejectedAndFailedHeadKeepsFifo()
    {
        var dir = Directory.CreateTempSubdirectory("GS01DE-replay-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            using var journal = new DurableOperationJournal(path);
            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            journal.Enqueue(first, new byte[] { 1 });
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> replay = journal.ReplayOneAsync(async (_, _, _) =>
            {
                entered.TrySetResult(true);
                await release.Task.WaitAsync(Timeout);
                throw new IOException("test handler failure");
            });
            try
            {
                await entered.Task.WaitAsync(Timeout);
                await Assert.ThrowsAsync<InvalidOperationException>(() => journal.ReplayOneAsync((_, _, _) => Task.CompletedTask));
                Assert.Throws<InvalidOperationException>(journal.Dispose);
                Assert.False(journal.TryResetDrained());
                journal.Enqueue(second, new byte[] { 2 });
            }
            finally { release.TrySetResult(true); }

            await Assert.ThrowsAsync<IOException>(() => replay);
            Assert.Equal(2, journal.PendingCount);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                journal.ReplayOneAsync((_, _, _) => Task.CompletedTask, cancelled.Token));
            Assert.Equal(2, journal.PendingCount);
            var order = new List<Guid>();
            while (await journal.ReplayOneAsync((id, _, _) => { order.Add(id); return Task.CompletedTask; })) { }
            Assert.Equal(new[] { first, second }, order.ToArray());
        }
        finally { dir.Delete(true); }
    }
}
