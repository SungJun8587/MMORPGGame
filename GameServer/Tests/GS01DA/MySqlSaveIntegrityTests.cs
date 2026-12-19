using Core.Data;
using Game.Persistence;
using Game.Persistence.MySql;
using Game.ZoneCommon;
using MySqlConnector;
using Xunit;

namespace Game.Persistence.Tests;

public sealed class MySqlSaveIntegrityTests
{
    [Fact]
    public async Task ReceiptSurvivesRestartAndRollsBackWithPlayerData()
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
        ulong id = (ulong)Random.Shared.NextInt64(1L << 50, 1L << 60);
        var first = new PlayerState { CharId = id, Level = 5, Interim = true };
        first.Wallet.Add(new(1, 7));
        using (var store = new MySqlPlayerStore(db))
        {
            Assert.Null(await store.LoadAsync(id, ct));
            Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(first, ct));
            Assert.Equal(1UL, (await store.TryAcquireOwnershipAsync(id, 0, 0, ct)).GetValueOrDefault());
            first.OwnershipEpoch = first.SaveRevision = 1;
            Assert.Equal(PlayerSaveResult.Applied, await store.SaveWithResultAsync(first, ct));
        }
        using var reopened = new MySqlPlayerStore(db);
        Assert.Equal(PlayerSaveResult.DuplicateVersion, await reopened.SaveWithResultAsync(first, ct));
        var conflict = PlayerStateCopy.Clone(first); conflict.Wallet[0] = new(1, 99);
        Assert.Equal(PlayerSaveResult.ConflictingVersion, await reopened.SaveWithResultAsync(conflict, ct));
        Assert.Equal(7u, (await reopened.LoadAsync(id, ct))!.Wallet.Single().Value);

        // Duplicate currency primary key forces the player-data write to fail after
        // version/receipt update; entire transaction must roll back.
        var invalid = PlayerStateCopy.Clone(first);
        invalid.SaveRevision = 2;
        invalid.Wallet.Add(new(1, 99));
        await Assert.ThrowsAnyAsync<Exception>(() => reopened.SaveWithResultAsync(invalid, ct));
        Assert.Equal(1UL, (await reopened.LoadAsync(id, ct))!.SaveRevision);
        Assert.Equal(PlayerSaveResult.DuplicateVersion, await reopened.SaveWithResultAsync(first, ct));

        // Simulate a pre-migration row: no historical hash can be fabricated.
        await using (var conn = new MySqlConnection(settings.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var command = new MySqlCommand("DELETE FROM player_save_payload WHERE char_id = @id", conn);
            command.Parameters.AddWithValue("@id", id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }
        Assert.Equal(PlayerSaveResult.UnverifiedVersion, await reopened.SaveWithResultAsync(first, ct));
        conflict.SaveRevision = 2;
        Assert.Equal(PlayerSaveResult.Applied, await reopened.SaveWithResultAsync(conflict, ct));
        Assert.Equal(PlayerSaveResult.DuplicateVersion, await reopened.SaveWithResultAsync(conflict, ct));
        Assert.Equal(PlayerSaveResult.StaleVersion, await reopened.SaveWithResultAsync(first, ct));
        Assert.Equal(99u, (await reopened.LoadAsync(id, ct))!.Wallet.Single().Value);
        // Deliberately retain isolated test rows for diagnosis; discard test DB afterwards.
    }
}
