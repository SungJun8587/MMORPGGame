using Core.Data;
using Core.Util;
using Game.Persistence;
using Game.Persistence.MySql;
using Game.ZoneCommon;
using MySqlConnector;
using Xunit;

namespace Game.Persistence.Tests;

// Opt-in: use the existing disposable GS01DA integration database. No production DB.
public sealed class GS01DBMySqlJournalTests
{
    private static MySqlDb Open()
    {
        string cs = Environment.GetEnvironmentVariable("GS01DA_MYSQL")
            ?? throw new InvalidOperationException("Set GS01DA_MYSQL to a disposable gs01da_test database.");
        var settings = new MySqlConnectionStringBuilder(cs);
        if (!settings.Database.StartsWith("gs01da_test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database name must start with gs01da_test.");
        return new MySqlDb(settings.ConnectionString);
    }

    private static ulong NextId() => (ulong)Random.Shared.NextInt64(1L << 50, 1L << 60);
    private static PlayerState State(ulong id, uint amount = 7)
    {
        var state = new PlayerState { CharId = id, Level = 5, Interim = true };
        state.Wallet.Add(new(1, amount));
        return state;
    }

    [Fact]
    public async Task LegacyReceiptSurvivesStoreRestartAndProofOnlyNeverOverwrites()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        using var db = Open();
        await MigrationRunner.MigrateAsync(db, MigrationScripts.FromAssembly(typeof(IPlayerStore).Assembly, "Game.Persistence.Schema."), ct);
        ulong id = NextId();
        Guid op = Guid.NewGuid(), latestOp = Guid.NewGuid();
        var original = State(id);
        var latest = State(id, 99);
        using (var store = new MySqlPlayerStore(db))
        {
            await store.VerifyJournalStoreAsync(ct);
            Assert.Null(await store.LoadAsync(id, ct));
            Assert.Equal(PlayerSaveResult.Applied, await store.SaveJournaledAsync(op, original, Guid.Empty, false, true, ct));
            Assert.Equal(PlayerSaveResult.Applied, await store.SaveJournaledAsync(latestOp, latest, Guid.Empty, false, true, ct));
        }
        using var reopened = new MySqlPlayerStore(db);
        Assert.Equal(PlayerSaveResult.DuplicateOperation, await reopened.SaveJournaledAsync(op, original, Guid.Empty, false, false, ct));
        Assert.Equal(PlayerSaveResult.ConflictingVersion, await reopened.SaveJournaledAsync(op, latest, Guid.Empty, false, true, ct));
        Assert.Equal(PlayerSaveResult.UnverifiedVersion, await reopened.SaveJournaledAsync(Guid.NewGuid(), original, Guid.Empty, false, false, ct));
        Assert.Equal(99u, (await reopened.LoadAsync(id, ct))!.Wallet.Single().Value);

        // Reproduce a process crash after DB commit, before local journal ACK:
        // create the still-pending journal record, then reopen using the real backend.
        var dir = Directory.CreateTempSubdirectory("GS01DB-db-");
        try
        {
            string path = Path.Combine(dir.FullName, "player.journal");
            using (var journal = new DurableOperationJournal(path))
                journal.Enqueue(op, PlayerJournalRecord.Encode(original, Guid.Empty, false, true));
            using (var adapter = new WriteBehindPlayerStore(new MySqlPlayerStore(db), journalPath: path))
            {
                Assert.Equal(1L, adapter.Saved);
                Assert.Equal(0, adapter.JournalDurablePending);
                Assert.Equal(0L, adapter.JournalReceiptCleanupFailures);
            }
            Assert.Equal(0L, new FileInfo(path).Length);
            Assert.Equal(PlayerSaveResult.UnverifiedVersion, await reopened.SaveJournaledAsync(op, original, Guid.Empty, false, false, ct));
            Assert.Equal(99u, (await reopened.LoadAsync(id, ct))!.Wallet.Single().Value);
        }
        finally { dir.Delete(true); }
        await reopened.ForgetJournalReceiptAsync(latestOp, ct);
    }

    [Fact]
    public async Task GS01DDBatchCleanupDeletesOnlyValidatedAckedOperationIds()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        using var db = Open();
        await MigrationRunner.MigrateAsync(db, MigrationScripts.FromAssembly(typeof(IPlayerStore).Assembly, "Game.Persistence.Schema."), ct);
        using var store = new MySqlPlayerStore(db);
        var state = State(NextId());
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        try
        {
            foreach (Guid id in ids)
            {
                PlayerSaveResult result = await store.SaveJournaledAsync(id, state, Guid.Empty, false, true, ct);
                Assert.True(result is PlayerSaveResult.Applied or PlayerSaveResult.Unchanged);
            }

            // Invalid batches must fail before deleting even a valid first ID.
            await Assert.ThrowsAsync<ArgumentException>(() => store.ForgetJournalReceiptsAsync(new[] { ids[0], Guid.Empty }, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.ForgetJournalReceiptsAsync(new[] { ids[0], ids[0] }, ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ForgetJournalReceiptsAsync(
                Enumerable.Range(0, IJournalReceiptBatchCleanupStore.MaxBatchSize + 1).Select(_ => Guid.NewGuid()).ToArray(), ct));
            foreach (Guid id in ids)
                Assert.Equal(PlayerSaveResult.DuplicateOperation, await store.SaveJournaledAsync(id, state, Guid.Empty, false, false, ct));

            // Create and durably acknowledge the two local operations in this
            // disposable test journal, matching the caller contract.
            var dir = Directory.CreateTempSubdirectory("GS01DD-db-");
            try
            {
                string path = Path.Combine(dir.FullName, "journal");
                using var journal = new DurableOperationJournal(path);
                foreach (Guid id in ids.Take(2))
                    journal.Enqueue(id, PlayerJournalRecord.Encode(state, Guid.Empty, false, true));
                for (int i = 0; i < 2; ++i)
                    Assert.True(await journal.ReplayOneAsync(async (id, _, token) =>
                        Assert.Equal(PlayerSaveResult.DuplicateOperation,
                            await store.SaveJournaledAsync(id, state, Guid.Empty, false, false, token)), ct));
                await store.ForgetJournalReceiptsAsync(ids.Take(2).ToArray(), ct);
                await store.ForgetJournalReceiptsAsync(ids.Take(2).ToArray(), ct); // idempotent cleanup
                await store.ForgetJournalReceiptsAsync(Array.Empty<Guid>(), ct);
                foreach (Guid id in ids.Take(2))
                    Assert.Equal(PlayerSaveResult.UnverifiedVersion, await store.SaveJournaledAsync(id, state, Guid.Empty, false, false, ct));
                Assert.Equal(PlayerSaveResult.DuplicateOperation, await store.SaveJournaledAsync(ids[2], state, Guid.Empty, false, false, ct));
                Assert.Equal(7u, (await store.LoadAsync(state.CharId, ct))!.Wallet.Single().Value);
            }
            finally { dir.Delete(true); }
        }
        finally
        {
            // Disposable test database only. The remaining receipt is intentionally
            // not ACKed above; delete it as test fixture cleanup.
            foreach (Guid id in ids) await store.ForgetJournalReceiptAsync(id, ct);
        }
    }

    [Fact]
    public async Task OwnedFinalReceiptAndPlayerVersionCommitAtomicallyAndSurviveOwnershipAdvance()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        using var db = Open();
        await MigrationRunner.MigrateAsync(db, MigrationScripts.FromAssembly(typeof(IPlayerStore).Assembly, "Game.Persistence.Schema."), ct);
        using var store = new MySqlPlayerStore(db);
        ulong id = NextId();
        var first = State(id);
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(first, ct));
        Assert.True(await store.BootstrapReleasedAsync(id, ct));
        Guid transfer = Guid.NewGuid();
        Assert.Equal(1UL, (await store.ReserveAsync(id, 0, 0, transfer, ct)).GetValueOrDefault());
        Assert.True(await store.TransitionAsync(id, 1, 0, transfer, PlayerOwnershipPhase.Reserved, PlayerOwnershipPhase.Restoring, ct));
        Assert.True(await store.TransitionAsync(id, 1, 0, transfer, PlayerOwnershipPhase.Restoring, PlayerOwnershipPhase.Active, ct));
        first.OwnershipEpoch = first.SaveRevision = 1;
        Guid failed = Guid.NewGuid();
        var malformed = PlayerStateCopy.Clone(first);
        malformed.Wallet.Add(new(1, 99)); // duplicate primary key, forces SQL rollback
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveJournaledAsync(failed, malformed, transfer, false, true, ct));
        Assert.Equal(PlayerSaveResult.UnverifiedVersion, await store.SaveJournaledAsync(failed, malformed, transfer, false, false, ct));
        Assert.Equal(0UL, (await store.LoadAsync(id, ct))!.SaveRevision);

        Guid interimOp = Guid.NewGuid(), finalOp = Guid.NewGuid();
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveJournaledAsync(interimOp, first, transfer, false, true, ct));
        Assert.True(await store.TransitionAsync(id, 1, 1, transfer, PlayerOwnershipPhase.Active, PlayerOwnershipPhase.Releasing, ct));
        var final = PlayerStateCopy.Clone(first);
        final.Interim = false; final.SaveRevision = 2; final.Wallet[0] = new(1, 42);
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveJournaledAsync(finalOp, final, transfer, true, true, ct));
        Assert.True(await store.HasCommittedFinalAsync(final, transfer, ct));
        Assert.Equal(PlayerOwnershipPhase.Released, (await store.LoadOwnershipAsync(id, ct))!.Phase);
        Guid newTransfer = Guid.NewGuid();
        Assert.Equal(2UL, (await store.ReserveAsync(id, 1, 2, newTransfer, ct)).GetValueOrDefault());
        Assert.Equal(PlayerSaveResult.DuplicateOperation, await store.SaveJournaledAsync(finalOp, final, transfer, true, true, ct));
        Assert.Equal(PlayerSaveResult.ConflictingVersion, await store.SaveJournaledAsync(finalOp, final, newTransfer, true, true, ct));
        var owner = await store.LoadOwnershipAsync(id, ct);
        Assert.Equal(2UL, owner!.OwnershipEpoch);
        Assert.Equal(newTransfer, owner.TransferId);
        Assert.Equal(PlayerOwnershipPhase.Reserved, owner.Phase);
        Assert.Equal(42u, (await store.LoadAsync(id, ct))!.Wallet.Single().Value);
        await store.ForgetJournalReceiptAsync(interimOp, ct);
        await store.ForgetJournalReceiptAsync(finalOp, ct);
    }
}
