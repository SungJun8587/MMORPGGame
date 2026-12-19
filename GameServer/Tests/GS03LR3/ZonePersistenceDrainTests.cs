using System.Collections.Concurrent;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;
using Game.ZoneCore;
using Xunit;

namespace Game.Server.GS03LR3.Tests;

// Synthetic cross-component fixture only: no actual Gateway, DB, ownership
// handoff, socket or production journal is used. Verify the explicit drain order:
// stop producers -> Zone.Stop drains accepted work -> store.Flush -> read proof.
public sealed class ZonePersistenceDrainTests
{
    private const int Capacity = 8;
    private static PlayerState State(ulong id, ulong revision, uint amount, bool interim)
    {
        var state = new PlayerState { CharId = id, Level = 5,
            OwnershipEpoch = 1, SaveRevision = revision, Interim = interim };
        state.Items.Add(new(1, amount));
        return state;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaturatedZoneDrainsAcceptedSnapshotsAndFinalControl(bool journal)
    {
        var backend = new InMemoryPlayerStore();
        var folder = Directory.CreateTempSubdirectory("GS03LR3-drain-");
        string path = Path.Combine(folder.FullName, "fixture.journal");
        try
        {
            var acknowledgements = new ConcurrentDictionary<(ulong, ulong), string>();
            using (var store = new WriteBehindPlayerStore(backend, flushIntervalMs: 60000,
                batchSize: 16, memoryQueueCapacity: Capacity + 1,
                journalPath: journal ? path : ""))
            {
                store.SaveCommittedWithPayload += (ack, hash) =>
                    acknowledgements[(ack.CharId, ack.SaveRevision)] = hash;
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var zone = new Zone(new ZoneConfig
                {
                    ZoneId = 999, TickIntervalMs = 10, TimerResolutionMs = 0,
                    MaxInboxSize = Capacity, MaxJobsPerTick = 1
                });
                int saveRejected = 0, jobsRan = 0, overflowRan = 0;
                void Save(PlayerState state)
                {
                    if (!store.Enqueue(state)) Interlocked.Increment(ref saveRejected);
                    state.Items.Clear(); // admission must capture an independent snapshot
                    Interlocked.Increment(ref jobsRan);
                }
                Assert.True(zone.Start());
                Task? stop = null;
                try
                {
                    Assert.True(zone.Post(_ =>
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(20)))
                            throw new TimeoutException("Fixture gate was not released.");
                    }));
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                    for (ulong i = 1; i <= Capacity; i++)
                    {
                        ulong id = i;
                        Assert.True(zone.Post(_ => Save(State(id, 1, (uint)id, true))));
                    }
                    Assert.False(zone.Post(_ => Interlocked.Increment(ref overflowRan)));
                    // Control work uses the same FIFO but bypasses the normal inbox cap.
                    Assert.True(zone.PostControl(_ => Save(State(1, 2, 99, false))));
                    stop = Task.Run(zone.Stop);
                    Assert.True(SpinWait.SpinUntil(() => !zone.IsRunning, TimeSpan.FromSeconds(5)));
                    Assert.False(zone.Post(_ => Interlocked.Increment(ref overflowRan)));
                    Assert.False(zone.PostControl(_ => Interlocked.Increment(ref overflowRan)));
                }
                finally
                {
                    release.Set();
                    if (stop != null) await stop.WaitAsync(TimeSpan.FromSeconds(30));
                    else zone.Stop();
                }

                Assert.Equal(Capacity + 1, jobsRan);
                Assert.Equal(0, overflowRan);
                Assert.Equal(0, saveRejected);
                Assert.Equal(0, zone.GetStats().PendingJobs);
                Assert.Equal(0UL, zone.GetStats().FailedJobs);
                Assert.True(store.Flush(30000));
                Assert.False(store.IsFaulted);
                Assert.Equal(0, store.Pending);
                Assert.Equal(0L, store.Dropped);
                Assert.Equal(Capacity, backend.Count);
                for (ulong id = 1; id <= Capacity; id++)
                {
                    var expected = id == 1 ? State(1, 2, 99, false) : State(id, 1, (uint)id, true);
                    var persisted = Assert.IsType<PlayerState>(await store.LoadCommittedAsync(id, default));
                    string hash = Convert.ToHexString(PlayerSavePayloadHash.Compute(expected));
                    Assert.Equal(hash, Convert.ToHexString(PlayerSavePayloadHash.Compute(persisted)));
                    Assert.True(acknowledgements.TryGetValue((id, expected.SaveRevision), out var actual));
                    Assert.Equal(hash, actual);
                }
                if (journal)
                {
                    Assert.Equal(0, store.JournalDurablePending);
                    Assert.Equal(0, store.AsyncJournalPending);
                    Assert.Equal(0L, store.JournalFailedRequests);
                }
            }
            if (journal)
            {
                // Disk journal is real, but backend is intentionally in-memory:
                // this is drained-file reopen, not proof of database crash durability.
                using (var inspection = new DurableJournalInspection(path))
                {
                    Assert.True(inspection.IsCompleteAuthoritative);
                    Assert.Empty(inspection.Pending);
                }
                using var reopened = new WriteBehindPlayerStore(backend, journalPath: path);
                Assert.Equal(0, reopened.Pending);
                Assert.Equal(0L, reopened.Saved);
                Assert.Equal(99u, backend.Peek(1)!.Items.Single().Value);
            }
        }
        finally { folder.Delete(true); }
    }
}
