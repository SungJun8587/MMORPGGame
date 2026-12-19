using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using MySqlConnector;

namespace Game.Persistence.MySql;

/// <summary>Read-only evidence inspection. No migrations, saves, receipt cleanup,
/// ownership operations, locking reads, or non-SELECT query text. Use a SELECT-only login.</summary>
public sealed class JournalEvidenceReader : IAsyncDisposable
{
    private readonly MySqlConnection _connection;
    private readonly MySqlTransaction _transaction;
    private JournalEvidenceReader(MySqlConnection connection, MySqlTransaction transaction)
    { _connection = connection; _transaction = transaction; }

    public static async Task<JournalEvidenceReader> OpenAsync(string connectionString, CancellationToken ct)
    {
        var settings = new MySqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, ConnectionTimeout = 5, DefaultCommandTimeout = 10
        };
        var conn = new MySqlConnection(settings.ConnectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            // REPEATABLE READ provides one InnoDB snapshot; the read-only transaction
            // independently prevents accidental DML in addition to least privileges.
            MySqlTransaction tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, true, ct).ConfigureAwait(false);
            return new JournalEvidenceReader(conn, tx);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Row
    {
        public ulong? OperationCharId { get; set; }
        public ushort? OperationHashVersion { get; set; }
        public byte[]? OperationHash { get; set; }
        public ulong? VersionEpoch { get; set; }
        public ulong? VersionRevision { get; set; }
        public ulong? PayloadEpoch { get; set; }
        public ulong? PayloadRevision { get; set; }
        public ushort? PayloadHashVersion { get; set; }
        public byte[]? PayloadHash { get; set; }
        public ulong? OwnerEpoch { get; set; }
        public string? OwnerTransfer { get; set; }
        public byte? OwnerPhase { get; set; }
        public ulong? ProducerCharId { get; set; }
        public ushort? FinalHashVersion { get; set; }
        public byte[]? FinalHash { get; set; }
    }

    private const string EvidenceSql = @"
SELECT j.char_id AS OperationCharId, j.hash_version AS OperationHashVersion, j.payload_hash AS OperationHash,
       v.ownership_epoch AS VersionEpoch, v.save_revision AS VersionRevision,
       p.ownership_epoch AS PayloadEpoch, p.save_revision AS PayloadRevision,
       p.hash_version AS PayloadHashVersion, p.payload_hash AS PayloadHash,
       o.ownership_epoch AS OwnerEpoch, o.transfer_id AS OwnerTransfer, o.phase AS OwnerPhase,
       pr.char_id AS ProducerCharId, f.hash_version AS FinalHashVersion, f.payload_hash AS FinalHash
FROM (SELECT @CharId AS char_id) AS x
LEFT JOIN player_journal_receipt j ON j.operation_id = @OperationId
LEFT JOIN player_save_version v ON v.char_id = x.char_id
LEFT JOIN player_save_payload p ON p.char_id = x.char_id
LEFT JOIN player_ownership o ON o.char_id = x.char_id
LEFT JOIN player_ownership_producer pr ON pr.char_id = x.char_id
LEFT JOIN player_final_save_receipt f ON f.char_id = x.char_id
  AND f.ownership_epoch = @Epoch AND f.save_revision = @Revision AND f.transfer_id = @Transfer";

    // One parameterized SELECT per operation. Do not invoke any writer API for evidence.
    public async Task<JournalDatabaseEvidence> ReadAsync(Guid operationId, PlayerJournalRecord record, CancellationToken ct)
    {
        var state = record.State;
        Row row = await _connection.QuerySingleAsync<Row>(new CommandDefinition(EvidenceSql,
            new { state.CharId, OperationId = operationId.ToString("N"), Epoch = state.OwnershipEpoch,
                Revision = state.SaveRevision, Transfer = record.TransferId.ToString("N") },
            _transaction, cancellationToken: ct)).ConfigureAwait(false);

        JournalOperationEvidence? op = row.OperationCharId.HasValue
            ? new JournalOperationEvidence(row.OperationCharId.Value, row.OperationHashVersion ?? 0, row.OperationHash) : null;
        JournalVersionEvidence? version = row.VersionEpoch.HasValue && row.VersionRevision.HasValue
            ? new JournalVersionEvidence(row.VersionEpoch.Value, row.VersionRevision.Value) : null;
        JournalPayloadEvidence? payload = row.PayloadEpoch.HasValue && row.PayloadRevision.HasValue
            ? new JournalPayloadEvidence(row.PayloadEpoch.Value, row.PayloadRevision.Value, row.PayloadHashVersion ?? 0, row.PayloadHash) : null;
        JournalOwnerEvidence? owner = row.OwnerEpoch.HasValue
            ? new JournalOwnerEvidence(row.OwnerEpoch.Value,
                Guid.TryParseExact(row.OwnerTransfer, "N", out Guid transfer) ? transfer : Guid.Empty,
                (PlayerOwnershipPhase)(row.OwnerPhase ?? byte.MaxValue)) : null;
        JournalFinalEvidence? final = row.FinalHashVersion.HasValue
            ? new JournalFinalEvidence(row.FinalHashVersion.Value, row.FinalHash) : null;
        return new JournalDatabaseEvidence(op, version, payload, owner, row.ProducerCharId.HasValue, final);
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose rolls back the read-only transaction; no commit or mutation is required.
        try { await _transaction.DisposeAsync().ConfigureAwait(false); }
        finally { await _connection.DisposeAsync().ConfigureAwait(false); }
    }
}
