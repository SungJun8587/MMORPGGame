using Core.Data;
using Xunit;

namespace Core.Tests;

public sealed class DatabaseLifetimeTests
{
    [Fact]
    public async Task DisposedDatabaseRejectsAllConnectionEntryPoints()
    {
        using var db = new MySqlDb("Server=127.0.0.1;Database=test;User ID=test", name: "lifetime_test");
        db.Dispose();
        db.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.OpenAsync(default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.OpenScriptConnectionAsync(default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.ExecuteOnceAsync<int>("test", (_, _) => Task.FromResult(1), default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.QueryWithRetryAsync<int>("test", (_, _) => Task.FromResult(1), default));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.InTransactionAsync("test", (_, _, _) => Task.CompletedTask, default));
    }
}
