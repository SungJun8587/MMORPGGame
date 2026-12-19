using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DASaveIntegrityTests
{
    private static PlayerState State(ulong id, ulong revision = 1, uint quantity = 7)
    {
        var s = new PlayerState { CharId = id, OwnershipEpoch = 1, SaveRevision = revision, Level = 5, Interim = true };
        s.Items.Add(new KeyValuePair<uint, uint>(1, quantity));
        return s;
    }

    [Fact]
    public async Task SameVersionRequiresSameSnapshotAndStaleCannotOverwrite()
    {
        var store = new InMemoryPlayerStore();
        var saved = State(1, 2);
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(saved, default));
        Assert.Equal(PlayerSaveResult.DuplicateVersion, await store.SaveWithResultAsync(PlayerStateCopy.Clone(saved), default));
        Assert.Equal(PlayerSaveResult.ConflictingVersion, await store.SaveWithResultAsync(State(1, 2, 99), default));
        Assert.Equal(PlayerSaveResult.StaleVersion, await store.SaveWithResultAsync(State(1, 1, 99), default));
        var legacy = State(1);
        legacy.OwnershipEpoch = legacy.SaveRevision = 0;
        Assert.Equal(PlayerSaveResult.StaleVersion, await store.SaveWithResultAsync(legacy, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(State(1, 2, 99), default));
        saved.Items.Clear();
        Assert.Equal(7u, store.Peek(1)!.Items.Single().Value);
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(State(1, 3, 99), default));
        Assert.Equal(99u, store.Peek(1)!.Items.Single().Value);
    }

    [Fact]
    public async Task BatchTiesFailBeforeAnyWriteButLegacyStillKeepsLast()
    {
        var store = new InMemoryPlayerStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveBatchWithResultsAsync(
            new[] { State(2), State(1, 3), State(1, 3, 99) }, default));
        Assert.Equal(0, store.Count);
        var latest = await store.SaveBatchWithResultsAsync(new[] { State(1, 1), State(1, 1, 9), State(1, 2, 42) }, default);
        Assert.Equal(PlayerSaveResult.Applied, latest[1]);
        Assert.Equal(42u, store.Peek(1)!.Items.Single().Value);
        var legacy = State(2); legacy.OwnershipEpoch = legacy.SaveRevision = 0;
        var later = PlayerStateCopy.Clone(legacy); later.Items[0] = new(1, 88);
        await store.SaveBatchAsync(new[] { legacy, later }, default);
        Assert.Equal(88u, store.Peek(2)!.Items.Single().Value);
    }

    [Fact]
    public void FullHashDistinguishesInterimInventoryAndNestedData()
    {
        var state = State(1);
        var hash = PlayerSavePayloadHash.Compute(state);
        Assert.Equal(PlayerSaveResult.DuplicateVersion, PlayerSavePayloadHash.CompareReceipt(hash, PlayerSavePayloadHash.Compute(PlayerStateCopy.Clone(state))));
        Assert.Equal(PlayerSaveResult.UnverifiedVersion, PlayerSavePayloadHash.CompareReceipt(null, hash));
        state.Interim = false;
        Assert.Equal(PlayerSaveResult.ConflictingVersion, PlayerSavePayloadHash.CompareReceipt(hash, PlayerSavePayloadHash.Compute(state)));
        state.Interim = true;
        state.Mails.Add(new MailRecord { MailId = 1, Title = "reward" });
        var nested = PlayerStateCopy.Clone(state);
        nested.Mails[0].Title = "other";
        Assert.False(PlayerSavePayloadHash.CompatibleEqualVersion(state, nested));
        state.SaveRevision = 0;
        Assert.Throws<ArgumentException>(() => PlayerSavePayloadHash.Validate(state));
    }

    [Fact]
    public async Task QueuedConflictAndOlderAreRejectedWithoutCapacityPenalty()
    {
        var backend = new InMemoryPlayerStore();
        using var store = new WriteBehindPlayerStore(backend, flushIntervalMs: 60000);
        var first = State(1, 2);
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveCommittedWithPayload += (_, hash) => notice.TrySetResult(hash);
        Assert.True(store.Enqueue(first));
        Assert.False(store.Enqueue(State(1, 2, 99)));
        Assert.False(store.Enqueue(State(1, 1, 99)));
        Assert.True(store.Enqueue(PlayerStateCopy.Clone(first)));
        Assert.Equal(2L, store.VersionRejected);
        Assert.Equal(0L, store.CapacityRejected);
        Assert.True(store.Flush(10000));
        Assert.Equal(Convert.ToHexString(PlayerSavePayloadHash.Compute(first)), await notice.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(7u, backend.Peek(1)!.Items.Single().Value);
    }

    [Fact]
    public void InFlightConflictingSnapshotCannotReplaceOriginal()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        PlayerState? saved = null;
        using var worker = new WriteBehindWorker<ulong, PlayerState>("GS01DA", (batch, _) =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            saved = batch[0].Value;
        }, (_, state, _) => saved = state, flushIntervalMs: 10,
            compareVersion: PlayerState.CompareVersion,
            compatibleEqualVersion: PlayerSavePayloadHash.CompatibleEqualVersion, rejectOlder: true);
        try
        {
            Assert.True(worker.Enqueue(1, State(1, 2)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(worker.Enqueue(1, State(1, 2, 99)));
            Assert.False(worker.Enqueue(1, State(1, 1, 99)));
            Assert.True(worker.TryGetPending(1, out PlayerState pending));
            Assert.Equal(7u, pending.Items.Single().Value);
        }
        finally { release.Set(); }
        Assert.True(worker.FlushWithoutLoss(10000));
        Assert.Equal(7u, saved!.Items.Single().Value);
        Assert.Equal(2L, worker.VersionRejected);
    }

    [Fact]
    public async Task VersionedJournalRejectsTruncationBeforeBackendWrite()
    {
        var temp = Directory.CreateTempSubdirectory("GS01DA-");
        try
        {
            var backend = new InMemoryPlayerStore();
            using var store = new WriteBehindPlayerStore(backend, journalPath: Path.Combine(temp.FullName, "save.journal"));
            var state = State(1);
            for (int i = 0; i < PlayerState.MaxItems; ++i) state.Items.Add(new((uint)i + 2, 1));
            Assert.False(await store.EnqueueJournalAsync(state).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(store.IsFaulted);
            Assert.Equal(0, backend.Count);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task VersionedJournalExactSnapshotReceivesPayloadAck()
    {
        var temp = Directory.CreateTempSubdirectory("GS01DA-");
        try
        {
            var backend = new InMemoryPlayerStore();
            using var store = new WriteBehindPlayerStore(backend, journalPath: Path.Combine(temp.FullName, "save.journal"));
            var state = State(1);
            var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.SaveCommittedWithPayload += (_, hash) => notice.TrySetResult(hash);
            Assert.True(await store.EnqueueJournalAsync(state).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(Convert.ToHexString(PlayerSavePayloadHash.Compute(state)), await notice.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(store.Flush(10000));
        }
        finally { temp.Delete(true); }
    }
}
