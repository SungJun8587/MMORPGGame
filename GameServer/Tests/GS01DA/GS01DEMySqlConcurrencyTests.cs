using Core.Data;
using Core.Util;
using Game.Persistence;
using Game.Persistence.MySql;
using Game.ZoneCommon;
using MySqlConnector;
using Xunit;

namespace Game.Persistence.Tests;

// Explicitly opt in to a disposable gs01da_test database. All writes use
// random fixture IDs; never point this suite at a game database.
public sealed class GS01DEMySqlConcurrencyTests
{
    private static string ConnectionString()
    {
        string cs = Environment.GetEnvironmentVariable("GS01DA_MYSQL")
            ?? throw new InvalidOperationException("Set GS01DA_MYSQL to a disposable gs01da_test database.");
        var settings = new MySqlConnectionStringBuilder(cs);
        if (!settings.Database.StartsWith("gs01da_test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database name must start with gs01da_test.");
        return settings.ConnectionString;
    }

    private static Task PrepareAsync(MySqlDb db, CancellationToken ct)
        => MigrationRunner.MigrateAsync(db, MigrationScripts.FromAssembly(typeof(IPlayerStore).Assembly, "Game.Persistence.Schema."), ct);

    private static ulong NextId() => (ulong)Random.Shared.NextInt64(1L << 50, 1L << 60);
    private static PlayerState State(ulong id, uint amount, bool versioned = false)
    {
        var state = new PlayerState
        {
            CharId = id, Level = 5, Interim = true,
            OwnershipEpoch = versioned ? 1UL : 0UL, SaveRevision = versioned ? 1UL : 0UL
        };
        state.Wallet.Add(new(1, amount));
        return state;
    }

    private static async Task<PlayerSaveResult[]> RaceAsync(MySqlPlayerStore first, Guid firstId, PlayerState firstState,
        MySqlPlayerStore second, Guid secondId, PlayerState secondState, CancellationToken ct)
    {
        // Distinct store instances / MySqlDb pools: no shared in-process save gate.
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PlayerSaveResult> Run(MySqlPlayerStore store, Guid id, PlayerState state)
        {
            await start.Task.WaitAsync(ct);
            return await store.SaveJournaledAsync(id, state, Guid.Empty, false, true, ct);
        }
        Task<PlayerSaveResult> a = Run(first, firstId, firstState);
        Task<PlayerSaveResult> b = Run(second, secondId, secondState);
        start.TrySetResult(true);
        return await Task.WhenAll(a, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSameOperationIdCannotCommitConflictingState(bool conflictingPayload)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        string cs = ConnectionString();
        using var firstDb = new MySqlDb(cs);
        using var secondDb = new MySqlDb(cs);
        await PrepareAsync(firstDb, ct);
        using var first = new MySqlPlayerStore(firstDb);
        using var second = new MySqlPlayerStore(secondDb);
        ulong id = NextId();
        Guid op = Guid.NewGuid();
        PlayerState a = State(id, 7), b = State(id, conflictingPayload ? 99u : 7u);
        try
        {
            Assert.Null(await first.LoadAsync(id, ct));
            PlayerSaveResult[] results = await RaceAsync(first, op, a, second, op, b, ct);
            int winner = Array.IndexOf(results, PlayerSaveResult.Applied);
            Assert.InRange(winner, 0, 1);
            Assert.Equal(conflictingPayload ? PlayerSaveResult.ConflictingVersion : PlayerSaveResult.DuplicateOperation,
                results[1 - winner]);
            PlayerState committed = winner == 0 ? a : b;
            Assert.Equal(committed.Wallet.Single().Value, (await second.LoadAsync(id, ct))!.Wallet.Single().Value);
            Assert.Equal(PlayerSaveResult.DuplicateOperation, await second.SaveJournaledAsync(op, committed, Guid.Empty, false, false, ct));
            if (conflictingPayload)
                Assert.Equal(PlayerSaveResult.ConflictingVersion, await first.SaveJournaledAsync(op,
                    winner == 0 ? b : a, Guid.Empty, false, false, ct));
        }
        finally { await first.ForgetJournalReceiptAsync(op, ct); } // test fixture only
    }

    [Fact]
    public async Task ConcurrentDifferentOperationsAtSameVersionHaveOnlyOneWinner()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        string cs = ConnectionString();
        using var firstDb = new MySqlDb(cs);
        using var secondDb = new MySqlDb(cs);
        await PrepareAsync(firstDb, ct);
        using var first = new MySqlPlayerStore(firstDb);
        using var second = new MySqlPlayerStore(secondDb);
        ulong id = NextId();
        Assert.Null(await first.LoadAsync(id, ct));
        Assert.Equal(PlayerSaveResult.Applied, await first.SaveWithResultAsync(State(id, 1), ct));
        Assert.Equal(1UL, (await first.TryAcquireOwnershipAsync(id, 0, 0, ct)).GetValueOrDefault());

        Guid[] ops = { Guid.NewGuid(), Guid.NewGuid() };
        PlayerState[] states = { State(id, 7, true), State(id, 99, true) };
        try
        {
            PlayerSaveResult[] results = await RaceAsync(first, ops[0], states[0], second, ops[1], states[1], ct);
            int winner = Array.IndexOf(results, PlayerSaveResult.Applied);
            Assert.InRange(winner, 0, 1);
            int loser = 1 - winner;
            Assert.Equal(PlayerSaveResult.ConflictingVersion, results[loser]);
            PlayerState committed = (await first.LoadAsync(id, ct))!;
            Assert.Equal(1UL, committed.OwnershipEpoch);
            Assert.Equal(1UL, committed.SaveRevision);
            Assert.Equal(states[winner].Wallet.Single().Value, committed.Wallet.Single().Value);
            Assert.Equal(PlayerSaveResult.DuplicateOperation, await second.SaveJournaledAsync(ops[winner],
                states[winner], Guid.Empty, false, false, ct));
            Assert.Equal(PlayerSaveResult.UnverifiedVersion, await second.SaveJournaledAsync(ops[loser],
                states[loser], Guid.Empty, false, false, ct));
        }
        finally
        {
            foreach (Guid op in ops) await first.ForgetJournalReceiptAsync(op, ct);
        }
    }

    // Calls the actual MySQL commit, then injects an uncertain outcome into the
    // adapter. It does NOT claim to drop a TCP packet or physically kill MySQL.
    private sealed class LostResponseStore(MySqlPlayerStore inner) : IPlayerStore, IJournaledPlayerSaveStore
    {
        public Guid OperationId { get; private set; }
        public PlayerSaveResult? CommittedResult { get; private set; }
        public Task VerifyJournalStoreAsync(CancellationToken ct) => inner.VerifyJournalStoreAsync(ct);
        public Task<PlayerState?> LoadAsync(ulong id, CancellationToken ct) => inner.LoadAsync(id, ct);
        public Task SaveAsync(PlayerState state, CancellationToken ct) => inner.SaveAsync(state, ct);
        public Task SaveBatchAsync(IReadOnlyList<PlayerState> states, CancellationToken ct) => inner.SaveBatchAsync(states, ct);
        public Task ForgetJournalReceiptAsync(Guid id, CancellationToken ct) => inner.ForgetJournalReceiptAsync(id, ct);
        public async Task<PlayerSaveResult> SaveJournaledAsync(Guid id, PlayerState state, Guid transfer, bool release,
            bool allowApply, CancellationToken ct)
        {
            OperationId = id;
            CommittedResult = await inner.SaveJournaledAsync(id, state, transfer, release, allowApply, ct);
            throw new JournalSaveRetryException(true, new IOException("GS01DE injected loss after real MySQL commit"));
        }
    }

    [Fact]
    public async Task RealCommitWithInjectedLostResponseRecoversWithoutOverwritingNewerLegacyState()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        string cs = ConnectionString();
        using var db = new MySqlDb(cs);
        await PrepareAsync(db, ct);
        using var actual = new MySqlPlayerStore(db);
        var wrapper = new LostResponseStore(actual);
        ulong charId = NextId();
        var original = State(charId, 7);
        var newer = State(charId, 99);
        Guid laterId = Guid.NewGuid();
        var dir = Directory.CreateTempSubdirectory("GS01DE-mysql-");
        string path = Path.Combine(dir.FullName, "journal");
        try
        {
            Assert.Null(await actual.LoadAsync(charId, ct));
            using (var adapter = new WriteBehindPlayerStore(wrapper, journalPath: path, journalOutageRetries: 0))
            {
                Assert.False(await adapter.EnqueueJournalAsync(original, ct).WaitAsync(ct));
                Assert.True(adapter.IsFaulted);
                Assert.Equal(1, adapter.JournalDurablePending);
                Assert.True(wrapper.CommittedResult.HasValue);
                Assert.Equal(PlayerSaveResult.Applied, wrapper.CommittedResult.Value);
                Assert.NotEqual(Guid.Empty, wrapper.OperationId);
                Assert.Equal(7u, (await actual.LoadAsync(charId, ct))!.Wallet.Single().Value);
            }
            using (var inspection = new DurableJournalInspection(path))
            {
                Assert.True(inspection.IsCompleteAuthoritative);
                Assert.Equal(0, inspection.AckedCount);
                Assert.Equal(wrapper.OperationId, Assert.Single(inspection.Pending).OperationId);
            }

            // A newer legacy state from another transaction must survive replay
            // of the historical operation (no epoch/revision fence on legacy).
            using var secondDb = new MySqlDb(cs);
            using var second = new MySqlPlayerStore(secondDb);
            Assert.Equal(PlayerSaveResult.Applied, await second.SaveJournaledAsync(laterId, newer,
                Guid.Empty, false, true, ct));
            using (var recovered = new WriteBehindPlayerStore(second, journalPath: path, journalOutageRetries: 0))
            {
                Assert.Equal(1L, recovered.Saved);
                Assert.Equal(0, recovered.JournalDurablePending);
                Assert.False(recovered.IsFaulted);
                Assert.Equal(99u, (await recovered.LoadCommittedAsync(charId, ct))!.Wallet.Single().Value);
            }
            Assert.Equal(0L, new FileInfo(path).Length);
            using var verifier = new MySqlPlayerStore(db);
            Assert.Equal(PlayerSaveResult.UnverifiedVersion, await verifier.SaveJournaledAsync(wrapper.OperationId,
                original, Guid.Empty, false, false, ct));
            Assert.Equal(PlayerSaveResult.DuplicateOperation, await verifier.SaveJournaledAsync(laterId,
                newer, Guid.Empty, false, false, ct));
        }
        finally
        {
            dir.Delete(true);
            if (wrapper.OperationId != Guid.Empty) await actual.ForgetJournalReceiptAsync(wrapper.OperationId, ct);
            await actual.ForgetJournalReceiptAsync(laterId, ct);
        }
    }
}
