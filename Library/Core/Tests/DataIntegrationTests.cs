using Core.Data;
using MySqlConnector;
using Xunit;

namespace Core.Tests;

public sealed class DataIntegrationTests
{
    private static string ConnectionString()
    {
        string cs = Environment.GetEnvironmentVariable("CORE_DATA_TEST_DB") ?? throw new InvalidOperationException("Set CORE_DATA_TEST_DB.");
        if (!new MySqlConnectionStringBuilder(cs).Database.Contains("test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to modify a non-test database.");
        return cs;
    }

    private static async Task<object?> Run(MySqlConnection conn, string sql)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpsertAndAtomicReplaceWithoutCallerTransaction()
    {
        await using var conn = new MySqlConnection(ConnectionString());
        await conn.OpenAsync();
        string table = "core_test_" + Guid.NewGuid().ToString("N");
        await Run(conn, $"CREATE TABLE {table} (owner INT NOT NULL, slot INT NOT NULL, v INT NOT NULL, PRIMARY KEY (owner, slot)) ENGINE=InnoDB");
        try
        {
            var columns = new[] { "owner", "slot", "v" };
            var keys = new[] { "owner", "slot" };
            await MySqlDb.UpsertRowsAsync(conn, null, table, columns, keys, new[] { new object?[] { 1, 1, 10 } }, default);
            await MySqlDb.UpsertRowsAsync(conn, null, table, columns, keys, new[] { new object?[] { 1, 1, 20 }, new object?[] { 1, 2, 30 } }, default);
            Assert.Equal(50, Convert.ToInt32(await Run(conn, $"SELECT SUM(v) FROM {table}")));

            // 넣기가 중복 키로 실패하면 지우기도 취소된다.
            await Assert.ThrowsAsync<MySqlException>(() => MySqlDb.ReplaceRowsAsync(conn, null, table, "owner", new object[] { 1 }, columns,
                new[] { new object?[] { 1, 5, 1 }, new object?[] { 1, 5, 2 } }, default));
            Assert.Equal(50, Convert.ToInt32(await Run(conn, $"SELECT SUM(v) FROM {table}")));

            await MySqlDb.ReplaceRowsAsync(conn, null, table, "owner", new object[] { 1 }, columns, new[] { new object?[] { 1, 7, 7 } }, default);
            Assert.Equal(7, Convert.ToInt32(await Run(conn, $"SELECT SUM(v) FROM {table}")));
        }
        finally { await Run(conn, $"DROP TABLE {table}"); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MigrationWaitsForLockLongerThanDefaultCommandTimeout()
    {
        var settings = new MySqlConnectionStringBuilder(ConnectionString()) { DefaultCommandTimeout = 1 };
        await using var holder = new MySqlConnection(ConnectionString());
        await holder.OpenAsync();
        string versions = "core_test_v" + Guid.NewGuid().ToString("N")[..8];
        string lockName = "core_data_migration:" + settings.Database + ":" + versions;
        if (lockName.Length > 64) lockName = lockName[..64];
        Assert.Equal(1, Convert.ToInt32(await Run(holder, $"SELECT GET_LOCK('{lockName}', 0)")));
        try
        {
            using var db = new MySqlDb(settings.ConnectionString, name: "migration_test");
            Task<int> migrate = MigrationRunner.MigrateAsync(db, Array.Empty<MigrationScript>(), default, lockTimeoutSec: 30, versionTable: versions);
            await Task.Delay(3000);
            Assert.False(migrate.IsCompleted);
            await Run(holder, $"SELECT RELEASE_LOCK('{lockName}')");
            Assert.Equal(0, await migrate);
        }
        finally { await Run(holder, $"DROP TABLE IF EXISTS {versions}"); }
    }
}
