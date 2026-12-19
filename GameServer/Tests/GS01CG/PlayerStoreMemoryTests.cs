using System.Collections.Concurrent;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class PlayerStoreMemoryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static PlayerState State(ulong id, uint count = 7)
    {
        var state = new PlayerState { CharId = id, Level = 5 };
        state.Items.Add(new KeyValuePair<uint, uint>(1, count));
        return state;
    }

    private sealed record Saved(PlayerState State, Guid TransferId, bool Release);

    private sealed class GateStore : IPlayerStore, IDurablePlayerOwnershipStore
    {
        internal readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<Saved> Writes = new();
        public Task<PlayerState?> LoadAsync(ulong charId, CancellationToken ct) => Task.FromResult<PlayerState?>(null);
        private async Task Save(PlayerState state, Guid transferId, bool release, CancellationToken ct)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(Timeout, ct);
            Writes.Enqueue(new Saved(PlayerStateCopy.Clone(state), transferId, release));
        }
        public Task SaveAsync(PlayerState state, CancellationToken ct) => Save(state, Guid.Empty, false, ct);
        public async Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct)
        {
            foreach (PlayerState item in states) await SaveAsync(item, ct);
        }
        public async Task<PlayerSaveResult> SaveOwnedAsync(PlayerState state, Guid transferId, bool release, CancellationToken ct)
        {
            await Save(state, transferId, release, ct);
            return PlayerSaveResult.Applied;
        }
        public Task<PlayerOwnershipSnapshot?> LoadOwnershipAsync(ulong charId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> BootstrapReleasedAsync(ulong charId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ulong?> ReserveAsync(ulong charId, ulong epoch, ulong revision, Guid transferId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> TransitionAsync(ulong charId, ulong epoch, ulong revision, Guid transferId, PlayerOwnershipPhase from, PlayerOwnershipPhase to, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task MemoryQueueBoundsUniqueKeysAndStillAcceptsUpdates()
    {
        var backend = new GateStore();
        using var store = new WriteBehindPlayerStore(backend, flushIntervalMs: 10, batchSize: 1, memoryQueueCapacity: 2);
        try
        {
            Assert.True(store.Enqueue(State(1)));
            await backend.Entered.Task.WaitAsync(Timeout); // first request is in flight
            Assert.True(store.Enqueue(State(2)));
            Assert.False(store.Enqueue(State(3)));
            var updated = State(2, 99);
            Assert.True(store.Enqueue(updated));
            updated.Items.Clear();
            Assert.Equal(2, store.Pending);
            Assert.Equal(1L, store.CapacityRejected);
        }
        finally { backend.Release.TrySetResult(true); }
        Assert.True(store.Flush(10000));
        Assert.Equal(0, store.Pending);
        Assert.Equal(new ulong[] { 1, 2 }, backend.Writes.Select(x => x.State.CharId).ToArray());
        Assert.Equal(99u, backend.Writes.Last().State.Items.Single().Value);
        Assert.True(store.Enqueue(State(3)));
        Assert.True(store.Flush(10000));
    }

    [Fact]
    public async Task JournalFullRejectsBeforeCopyAndSuccessfulAdmissionSurvivesCancellation()
    {
        var dir = Directory.CreateTempSubdirectory("GS01CG-player-");
        var backend = new GateStore();
        try
        {
            using var store = new WriteBehindPlayerStore(backend, journalPath: Path.Combine(dir.FullName, "player.journal"), ownedQueueCapacity: 1);
            using var cts = new CancellationTokenSource();
            Task<bool>? first = null, second = null;
            var transferId = Guid.NewGuid();
            var ack = new TaskCompletionSource<ZoneOwnedSaveAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.OwnedSaveCommitted += value => ack.TrySetResult(value);
            try
            {
                first = store.EnqueueJournalAsync(State(1));
                await backend.Entered.Task.WaitAsync(Timeout);
                var state = State(2, 42);
                state.OwnershipEpoch = 1;
                state.SaveRevision = 2;
                state.Interim = false;
                second = store.EnqueueOwnedAsync(state, transferId, true, cts.Token);
                state.Items.Clear();
                cts.Cancel();
                Assert.False(second.IsCompleted);
                // The rejected request deliberately contains a null mail record:
                // it would throw during deep-clone if admission performed cloning first.
                var invalid = State(3);
                invalid.Mails.Add(null!);
                Assert.False(await store.EnqueueJournalAsync(invalid).WaitAsync(Timeout));
                Assert.Equal(2, store.AsyncJournalPending);
                Assert.Equal(2, store.JournalQueuePeakPending);
                Assert.Equal(1L, store.CapacityRejected);
            }
            finally { backend.Release.TrySetResult(true); }
            Assert.True(await first!.WaitAsync(Timeout));
            Assert.True(await second!.WaitAsync(Timeout));
            ZoneOwnedSaveAck receipt = await ack.Task.WaitAsync(Timeout);
            Assert.Equal(transferId, receipt.TransferId);
            Assert.True(receipt.Release);
            Assert.True(store.Flush(10000));
            Assert.Equal(0, store.AsyncJournalPending);
            Assert.Equal(0L, store.JournalFailedRequests);
            Assert.Equal(new ulong[] { 1, 2 }, backend.Writes.Select(x => x.State.CharId).ToArray());
            Saved final = backend.Writes.Last();
            Assert.Equal(42u, final.State.Items.Single().Value);
            Assert.Equal(transferId, final.TransferId);
            Assert.True(final.Release);
            Assert.True(await store.EnqueueJournalAsync(State(3)).WaitAsync(Timeout));
        }
        finally { dir.Delete(true); }
    }
}
