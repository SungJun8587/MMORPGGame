using Core.Data;
using Game.Persistence;
using Game.Persistence.MySql;
using Game.ZoneCommon;
using MySqlConnector;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class GS01DCMySqlEvidenceTests
{
    [Fact]
    public async Task RealEvidenceReaderUsesOneSnapshotAndDoesNotConsumeReceipts()
    {
        string cs = Environment.GetEnvironmentVariable("GS01DA_MYSQL")
            ?? throw new InvalidOperationException("Use an isolated disposable gs01da_test database.");
        var settings = new MySqlConnectionStringBuilder(cs);
        if (!settings.Database.StartsWith("gs01da_test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database name must start with gs01da_test.");
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = cts.Token;
        using var db = new MySqlDb(settings.ConnectionString);
        await MigrationRunner.MigrateAsync(db, MigrationScripts.FromAssembly(typeof(IPlayerStore).Assembly, "Game.Persistence.Schema."), ct);
        using var store = new MySqlPlayerStore(db);
        ulong id = (ulong)Random.Shared.NextInt64(1L << 50, 1L << 60);
        var state = new PlayerState { CharId = id, Level = 5, Interim = true };
        state.Wallet.Add(new(1, 7));
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(state, ct));
        Assert.Equal(1UL, (await store.TryAcquireOwnershipAsync(id, 0, 0, ct)).GetValueOrDefault());
        state.OwnershipEpoch = state.SaveRevision = 1;
        Guid op = Guid.NewGuid();
        Assert.Equal(PlayerSaveResult.Applied, await store.SaveJournaledAsync(op, state, Guid.Empty, false, true, ct));
        var record = new PlayerJournalRecord(state, Guid.Empty, false, true);

        await using (var reader = await JournalEvidenceReader.OpenAsync(settings.ConnectionString, ct))
        {
            JournalDatabaseEvidence first = await reader.ReadAsync(op, record, ct);
            Assert.Equal(JournalRecoveryStatus.ExactOperationReceipt, JournalRecoveryAnalysis.Assess(record, first).Status);
            Assert.Equal(1UL, first.Version!.Revision);

            var next = PlayerStateCopy.Clone(state); next.SaveRevision = 2; next.Wallet[0] = new(1, 99);
            Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(next, ct));
            // Repeatable-read snapshot must stay at revision 1 despite a newer external commit.
            JournalDatabaseEvidence sameSnapshot = await reader.ReadAsync(op, record, ct);
            Assert.Equal(1UL, sameSnapshot.Version!.Revision);
            Assert.NotNull(sameSnapshot.Operation);
        }

        await using (var reader = await JournalEvidenceReader.OpenAsync(settings.ConnectionString, ct))
        {
            var latest = await reader.ReadAsync(op, record, ct);
            Assert.Equal(2UL, latest.Version!.Revision);
            Assert.Equal(JournalRecoveryStatus.ExactOperationReceipt, JournalRecoveryAnalysis.Assess(record, latest).Status);
            var noReceipt = await reader.ReadAsync(Guid.NewGuid(), record, ct);
            Assert.Equal(JournalRecoveryStatus.StaleVersion, JournalRecoveryAnalysis.Assess(record, noReceipt).Status);
        }
        // The diagnostic reader must not delete the operation receipt or modify newer data.
        Assert.Equal(PlayerSaveResult.DuplicateOperation, await store.SaveJournaledAsync(op, state, Guid.Empty, false, false, ct));
        Assert.Equal(99u, (await store.LoadAsync(id, ct))!.Wallet.Single().Value);
        await store.ForgetJournalReceiptAsync(op, ct);
    }
}
