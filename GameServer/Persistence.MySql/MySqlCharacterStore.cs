// Group-local character repository. Authentication must precede all calls.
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

public sealed class MySqlCharacterStore : ICharacterStore
{
    private readonly MySqlDb _db;
    private readonly bool _initializeOwnership;
    public MySqlCharacterStore(MySqlDb db, bool initializeOwnership = false)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _initializeOwnership = initializeOwnership;
    }
    // No writes or implicit migrations during the readiness check.
    public Task VerifySchemaAsync(CancellationToken ct)
        => _db.QueryWithRetryAsync("character.schema", async (conn, t) =>
        {
            await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition(
                "SELECT account_id FROM character_account_gate LIMIT 1", cancellationToken: t)).ConfigureAwait(false);
            await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition(
                "SELECT char_id FROM characters LIMIT 1", cancellationToken: t)).ConfigureAwait(false);
            await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition(
                "SELECT char_id FROM players LIMIT 1", cancellationToken: t)).ConfigureAwait(false);
            return true;
        }, ct);

    private sealed class CharRow
    {
        public ulong CharId { get; set; }
        public ulong AccountId { get; set; }
        public string Name { get; set; } = "";
        public uint HeroId { get; set; }
        public uint Level { get; set; }
    }

    private static CharacterInfo ToInfo(CharRow r) => new CharacterInfo { CharId = r.CharId, AccountId = r.AccountId, Name = r.Name, HeroId = r.HeroId, Level = r.Level == 0 ? 1u : r.Level };

    // 레벨은 캐릭터 상태 표(players)에서 가져온다. 아직 저장된 적이 없으면 NULL -> 1.
    private const string ListSql =
        "SELECT c.char_id AS CharId, c.account_id AS AccountId, c.name AS Name, c.hero_id AS HeroId, COALESCE(p.level, 1) AS Level " +
        "FROM characters c LEFT JOIN players p ON p.char_id = c.char_id WHERE c.account_id = @Id ORDER BY c.char_id";

    public Task<IReadOnlyList<CharacterInfo>> ListCharactersAsync(ulong accountId, CancellationToken ct)
        => _db.QueryWithRetryAsync("character.list", async (conn, t) =>
        {
            IEnumerable<CharRow> rows = await conn.QueryAsync<CharRow>(new CommandDefinition(ListSql, new { Id = accountId }, cancellationToken: t)).ConfigureAwait(false);
            return (IReadOnlyList<CharacterInfo>)rows.Select(ToInfo).ToList();
        }, ct);

    public async Task<CreateCharacterOutcome> CreateCharacterAsync(ulong accountId, string name, uint heroId, int maxChars, CancellationToken ct)
    {
        if (accountId == 0) return new CreateCharacterOutcome(AccountResult.NotAuthenticated);
        if (maxChars < 1 || maxChars > AccountLimits.MaxListed) throw new ArgumentOutOfRangeException(nameof(maxChars));
        CreateCharacterOutcome outcome = default;
        await _db.InTransactionAsync("character.create", async (conn, tx, t) =>
        {
            // The authenticated AccountId comes from the central account service.
            // Serialize creators across gateways using a permanent group-local lock row.
            outcome = default;
            await conn.ExecuteAsync(new CommandDefinition(
                "INSERT INTO character_account_gate (account_id) VALUES (@Id) ON DUPLICATE KEY UPDATE account_id=account_id",
                new { Id = accountId }, tx, cancellationToken: t)).ConfigureAwait(false);
            ulong? locked = await conn.ExecuteScalarAsync<ulong?>(new CommandDefinition(
                "SELECT account_id FROM character_account_gate WHERE account_id=@Id FOR UPDATE",
                new { Id = accountId }, tx, cancellationToken: t)).ConfigureAwait(false);
            if (locked != accountId) throw new InvalidOperationException("Character gate lock failed.");
            long count = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM characters WHERE account_id = @Id", new { Id = accountId }, tx, cancellationToken: t)).ConfigureAwait(false);
            if (count >= maxChars) { outcome = new CreateCharacterOutcome(AccountResult.CharLimit); return; }
            ulong id;
            try
            {
                id = await conn.ExecuteScalarAsync<ulong>(new CommandDefinition(
                    "INSERT INTO characters (account_id, name, hero_id) VALUES (@Acc, @Name, @Hero); SELECT LAST_INSERT_ID();",
                    new { Acc = accountId, Name = name, Hero = heroId }, tx, cancellationToken: t)).ConfigureAwait(false);
            }
            catch (MySqlException e) when (e.Number == DbErrors.DuplicateEntry)
            {
                outcome = new CreateCharacterOutcome(AccountResult.CharNameTaken);
                return;
            }
            if (id == 0) throw new InvalidOperationException("Invalid character identity.");
            if (_initializeOwnership)
            {
                var initial = new { CharId = id, HeroId = heroId, TransferId = Guid.NewGuid().ToString("N") };
                // Do not catch duplicate errors here: any initialization failure must roll back character creation.
                await conn.ExecuteAsync(new CommandDefinition("INSERT INTO players (char_id, hero_id, level) VALUES (@CharId, @HeroId, 1)", initial, tx, cancellationToken: t)).ConfigureAwait(false);
                await conn.ExecuteAsync(new CommandDefinition("INSERT INTO player_save_version (char_id, ownership_epoch, save_revision) VALUES (@CharId, 0, 0)", initial, tx, cancellationToken: t)).ConfigureAwait(false);
                await conn.ExecuteAsync(new CommandDefinition("INSERT INTO player_ownership (char_id, ownership_epoch, transfer_id, phase) VALUES (@CharId, 0, @TransferId, 0)", initial, tx, cancellationToken: t)).ConfigureAwait(false);
            }
            outcome = new CreateCharacterOutcome(AccountResult.Ok, new CharacterInfo { CharId = id, AccountId = accountId, Name = name, HeroId = heroId, Level = 1 });
        }, ct, System.Data.IsolationLevel.ReadCommitted).ConfigureAwait(false);
        return outcome;
    }

    public Task<CharacterInfo?> GetCharacterAsync(ulong accountId, ulong charId, CancellationToken ct)
        => _db.QueryWithRetryAsync("character.get", async (conn, t) =>
        {
            CharRow? r = await conn.QueryFirstOrDefaultAsync<CharRow>(new CommandDefinition(
                "SELECT c.char_id AS CharId, c.account_id AS AccountId, c.name AS Name, c.hero_id AS HeroId, COALESCE(p.level, 1) AS Level " +
                "FROM characters c LEFT JOIN players p ON p.char_id = c.char_id WHERE c.char_id = @Char AND c.account_id = @Acc",
                new { Char = charId, Acc = accountId }, cancellationToken: t)).ConfigureAwait(false);
            return r == null ? null : ToInfo(r);
        }, ct);
}
