// Central account-only repository. Does not access group character/player tables.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Data;
using Dapper;
using Game.ZoneCommon;
using MySqlConnector;

namespace Game.Persistence.MySql;

public sealed class MySqlIdentityStore : IAccountIdentityStore, IDisposable
{
    private readonly MySqlDb _db;
    public MySqlIdentityStore(string connectionString) => _db = new MySqlDb(connectionString, name: "account");
    public void Dispose() => _db.Dispose();
    public Task VerifySchemaAsync(CancellationToken ct)
        => _db.QueryWithRetryAsync("account.schema", async (conn, t) =>
        {
            await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition("SELECT account_id FROM accounts LIMIT 1", cancellationToken: t)).ConfigureAwait(false);
            return true;
        }, ct);

    private sealed class AccountRow
    {
        public ulong AccountId { get; set; }
        public string Name { get; set; } = "";
        public string PasswordHash { get; set; } = "";
    }

    private static AccountInfo ToInfo(AccountRow r) => new AccountInfo { AccountId = r.AccountId, Name = r.Name, PasswordHash = r.PasswordHash };

    public async Task<ulong> CreateAccountAsync(string name, string passwordHash, CancellationToken ct)
    {
        ulong id = 0;
        await _db.InTransactionAsync("account.create", async (conn, tx, t) =>
        {
            id = 0;
            try
            {
                id = await conn.ExecuteScalarAsync<ulong>(new CommandDefinition(
                    "INSERT INTO accounts (name, password_hash) VALUES (@Name, @Hash); SELECT LAST_INSERT_ID();",
                    new { Name = name, Hash = passwordHash }, tx, cancellationToken: t)).ConfigureAwait(false);
            }
            catch (MySqlException e) when (e.Number == DbErrors.DuplicateEntry)
            {
                id = 0;         // 같은 이름이 이미 있다
            }
        }, ct).ConfigureAwait(false);
        return id;
    }

    public Task<AccountInfo?> FindByNameAsync(string name, CancellationToken ct)
        => _db.QueryWithRetryAsync("account.find", async (conn, t) =>
        {
            AccountRow? r = await conn.QueryFirstOrDefaultAsync<AccountRow>(new CommandDefinition(
                "SELECT account_id AS AccountId, name AS Name, password_hash AS PasswordHash FROM accounts WHERE name = @Name",
                new { Name = name }, cancellationToken: t)).ConfigureAwait(false);
            return r == null ? null : ToInfo(r);
        }, ct);

    public Task<AccountInfo?> GetAsync(ulong accountId, CancellationToken ct)
        => _db.QueryWithRetryAsync("account.get", async (conn, t) =>
        {
            AccountRow? r = await conn.QueryFirstOrDefaultAsync<AccountRow>(new CommandDefinition(
                "SELECT account_id AS AccountId, name AS Name, password_hash AS PasswordHash FROM accounts WHERE account_id = @Id",
                new { Id = accountId }, cancellationToken: t)).ConfigureAwait(false);
            return r == null ? null : ToInfo(r);
        }, ct);

    public Task UpdatePasswordHashAsync(ulong accountId, string passwordHash, CancellationToken ct)
        => _db.ExecuteOnceAsync("account.rehash", async (conn, t) =>
        {
            await conn.ExecuteAsync(new CommandDefinition("UPDATE accounts SET password_hash = @Hash WHERE account_id = @Id",
                new { Id = accountId, Hash = passwordHash }, cancellationToken: t)).ConfigureAwait(false);
            return true;
        }, ct);

}
