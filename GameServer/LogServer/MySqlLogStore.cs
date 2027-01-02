using System.Data;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using MySqlConnector;
using Core.EventLog;

namespace Game.LogServer;

public sealed class MySqlLogStore(CollectorOptions options, string connectionString, Action<string>? report = null) : ILogStore
{
    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var db = new MySqlConnection(connectionString);
        try { await db.OpenAsync(ct); using var utc = new MySqlCommand("SET time_zone = '+00:00'", db); await utc.ExecuteNonQueryAsync(ct); return db; }
        catch { await db.DisposeAsync(); throw; }
    }

    private static MySqlCommand Command(MySqlConnection db, MySqlTransaction? tx, string sql, params (string, object?)[] values)
    {
        var cmd = new MySqlCommand(sql, db, tx);
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private async Task CheckScopeAsync(MySqlConnection db, MySqlTransaction? tx, CancellationToken ct)
    {
        using (var cmd = Command(db, tx, "SELECT scope_kind, group_id, schema_version FROM log_scope WHERE singleton=1"))
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || reader.GetString(0) != options.Scope || reader.GetInt32(1) != options.GroupId || reader.GetInt32(2) != 1)
                throw new InvalidDataException("LogDB identity/schema mismatch.");
        }
        if (options.GroupId > 0)
        {
            using var feature = Command(db, tx, "SELECT feature_version FROM log_schema_features WHERE feature_name='economy'");
            if (await feature.ExecuteScalarAsync(ct) is not int version || version != 2)
                throw new InvalidDataException("Group LogDB requires economy migration 002.");
        }
    }

    private async Task<bool> NumericReadyAsync(MySqlConnection db,MySqlTransaction? tx,CancellationToken ct)
    {
        bool ready=await NumericLogProjection.IsReadyAsync(db,tx,options.GroupId,ct);
        if(options.RequireNumericProjection&&!ready)throw new InvalidDataException("Required numeric LogDB is not visible or ready.");
        return ready;
    }

    public async Task VerifyScopeAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await CheckScopeAsync(db, null, ct);
        await NumericReadyAsync(db,null,ct);
    }

    public async Task VerifyTablesAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await CheckScopeAsync(db, null, ct);
        string[] queries = [
            "SELECT event_id,payload_hash,payload FROM log_events LIMIT 0",
            "SELECT file_id,byte_offset,completed FROM log_file_checkpoints LIMIT 0"
        ];
        if (options.GroupId > 0)
            queries = queries.Concat(new[] {
                "gold_logs","red_diamond_logs","blue_diamond_logs","equipment_logs",
                "equipment_enhance_logs","equipment_upgrade_logs","equipment_option_logs",
                "equipment_socket_logs","equipment_state_logs","item_logs"
            }.Select(table => "SELECT event_id,transaction_id FROM " + table + " LIMIT 0")).ToArray();
        if (await NumericReadyAsync(db,null,ct))
            queries = queries.Concat(NumericLogProjection.Tables(options.GroupId).Select(table => "SELECT * FROM " + table + " LIMIT 0")).ToArray();
        foreach (string sql in queries)
        {
            using var cmd = Command(db, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(ct);
        }
    }

    internal static async Task<Checkpoint> ReadCheckpointAsync(MySqlConnection db, MySqlTransaction? tx, FileIdentity file, bool locked, CancellationToken ct)
    {
        using var cmd = Command(db, tx, "SELECT relative_path, content_hash, total_bytes, byte_offset, event_count, completed FROM log_file_checkpoints WHERE file_id=@id" + (locked ? " FOR UPDATE" : ""), ("@id", file.Id));
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(0, 0, false);
        if (reader.GetString(0) != file.RelativePath || !((byte[])reader.GetValue(1)).SequenceEqual(file.Hash) || reader.GetInt64(2) != file.Length)
            throw new InvalidDataException("Immutable file identity conflict.");
        return new(reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5));
    }

    public async Task<Checkpoint> ReadAsync(FileIdentity file, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await CheckScopeAsync(db, null, ct);
        return await ReadCheckpointAsync(db, null, file, false, ct);
    }

    public async Task<bool> CommitAsync(FileIdentity file, Checkpoint expected, IReadOnlyList<LogRow> rows, CancellationToken ct)
        => await CommitCoreAsync(file, expected, rows, null, ct);

    // A recovery pass reads from zero but never rewinds the durable cursor.
    internal Task<bool> ReplayBatchAsync(FileIdentity file, Checkpoint expected, IReadOnlyList<LogRow> rows,
        Checkpoint original, CancellationToken ct) => CommitCoreAsync(file, expected, rows, original, ct);

    private async Task<bool> CommitCoreAsync(FileIdentity file, Checkpoint expected, IReadOnlyList<LogRow> rows,
        Checkpoint? original, CancellationToken ct)
    {
        if (expected.Complete || rows.Count == 0 || rows[0].EndOffset <= expected.Offset || rows[^1].EndOffset > file.Length)
            throw new InvalidDataException("Invalid batch.");
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await CheckScopeAsync(db, tx, ct);
        bool numeric=await NumericReadyAsync(db,tx,ct);
        using (var cmd = Command(db, tx, """
            INSERT INTO log_file_checkpoints(file_id,relative_path,content_hash,total_bytes,byte_offset,event_count,completed)
            VALUES(@id,@path,@hash,@length,0,0,0)
            ON DUPLICATE KEY UPDATE file_id=file_id
            """, ("@id",file.Id),("@path",file.RelativePath),("@hash",file.Hash),("@length",file.Length)))
            await cmd.ExecuteNonQueryAsync(ct);
        if (await ReadCheckpointAsync(db, tx, file, true, ct) != (original ?? expected))
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        var clock=System.Diagnostics.Stopwatch.StartNew();
        int dataCommands=0, uniqueCount=rows.Count;
        long offset = expected.Offset;
        foreach (var row in rows)
        {
            if (row.EndOffset <= offset || row.EndOffset > file.Length) throw new InvalidDataException("Invalid batch offset.");
            offset = row.EndOffset;
            var e = row.Envelope.Event;
            var s = row.Envelope.Source;
            if (s.GroupId != options.GroupId || ((e.Economy != null || e.Gameplay != null || e.EquipmentOwnership != null || e.SaveReason != null) && options.GroupId <= 0))
                throw new InvalidDataException("Cross-group batch.");
            EventLogFormat.ValidateEnvelope(row.Envelope);
        }
        if(options.UseBatchWrites)
        {
            var unique=MySqlBatchWriter.UniqueRows(rows);
            uniqueCount=unique.Length;
            dataCommands=await MySqlBatchWriter.WriteAsync(db,tx,unique,options.GroupId,numeric,ct);
            foreach(var row in unique)
                if(row.Envelope.Event.SaveReason!=null)
                {
                    await IndexSaveReasonAsync(db,tx,row.Envelope,ct);dataCommands++;
                }
        }
        else foreach(var row in rows)
        {
            var e=row.Envelope.Event;var s=row.Envelope.Source;
            string eventId = e.EventId.ToString("D");
            using (var cmd = Command(db, tx, """
                INSERT INTO log_events(event_id, event_version, occurred_utc, category, event_kind, result, server_role,
                    group_id, channel_id, zone_id, instance_id, run_id, account_id, character_id, session_id,
                    correlation_id, transport_session_id, currency_transaction_id, currency_id, currency_delta,
                    balance_before, balance_after, balance_version, payload, payload_hash)
                VALUES(@event,@version,@utc,@category,@kind,@result,@role,@group,@channel,@zone,@instance,@run,@account,
                    @character,@session,@correlation,@transport,@currencyTx,@currencyId,@delta,@before,@after,@balanceVersion,@payload,@hash)
                ON DUPLICATE KEY UPDATE event_id=event_id
                """, ("@event",eventId),("@version",row.Envelope.EventVersion),("@utc",e.TimestampUtc.UtcDateTime),
                ("@category",e.Category.ToString()),("@kind",e.Kind.ToString()),("@result",e.Result.ToString()),
                ("@role",s.ServerRole),("@group",s.GroupId),("@channel",s.ChannelId),("@zone",s.ZoneId),("@instance",s.InstanceId),
                ("@run",s.RunId.ToString("D")),("@account",e.AccountId),("@character",e.CharacterId),
                ("@session",e.SessionId?.ToString("D")),("@correlation",e.CorrelationId?.ToString("D")),("@transport",e.TransportSessionId),
                ("@currencyTx",e.Currency?.TransactionId.ToString("D")),("@currencyId",e.Currency?.CurrencyId),
                ("@delta",e.Currency?.Delta),("@before",e.Currency?.BalanceBefore),("@after",e.Currency?.BalanceAfter),
                ("@balanceVersion",e.Currency?.BalanceVersion),("@payload",Encoding.UTF8.GetString(row.Payload)),("@hash",row.Hash)))
                await cmd.ExecuteNonQueryAsync(ct);
            using var check = Command(db, tx, "SELECT payload_hash FROM log_events WHERE event_id=@event FOR UPDATE", ("@event",eventId));
            if (await check.ExecuteScalarAsync(ct) is not byte[] saved || !saved.SequenceEqual(row.Hash))
                throw new InvalidDataException("Event ID payload conflict.");
            if(numeric) await NumericLogProjection.InsertReceiptAsync(db,tx,eventId,ct);
            if (e.Economy != null) await InsertEconomyAsync(db, tx, row.Envelope, ct);
            if(numeric && e.Economy != null) await NumericLogProjection.InsertDetailAsync(db,tx,EconomySql.Project(e.Economy).Table,eventId,ct);
            if (e.SaveReason != null) await IndexSaveReasonAsync(db, tx, row.Envelope, ct);
            dataCommands+=2+(numeric?2:0)+(e.Economy!=null?(numeric?3:1):0)+(e.SaveReason!=null?1:0);
        }
        // Intermediate batches are idempotent. A failed pass can be restarted from zero.
        if (original == null || (offset == file.Length && original != new Checkpoint(offset, checked(expected.Count + rows.Count), true)))
        using (var cmd = Command(db, tx, """
            UPDATE log_file_checkpoints SET byte_offset=@offset,event_count=@count,completed=@complete,
                updated_utc=UTC_TIMESTAMP(6) WHERE file_id=@id
            """, ("@offset",offset),("@count",checked(expected.Count + rows.Count)),("@complete",offset == file.Length),("@id",file.Id)))
        {
            if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidDataException("Checkpoint update failed.");
        }
        await tx.CommitAsync(ct);
        if(options.ReportBatchMetrics)
        {
            // Diagnostic failure must never change the result of a completed transaction.
            try { report?.Invoke(FormattableString.Invariant($"Batch committed: mode={(options.UseBatchWrites?"batch":"single")}, numeric={numeric}, rows={rows.Count}, unique={uniqueCount}, dataCommands={dataCommands}, elapsedMs={clock.Elapsed.TotalMilliseconds:F1}")); }
            catch { }
        }
        return true;
    }

    // The index and checkpoint commit atomically. Preserve all distinct candidates;
    // query-time matching excludes conflicting evidence instead of selecting a winner.
    private static async Task IndexSaveReasonAsync(MySqlConnection db, MySqlTransaction tx, EventEnvelope envelope, CancellationToken ct)
    {
        var e=envelope.Event; var s=envelope.Source; var r=e.SaveReason!;
        byte[] before=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(r.Before,EventLogFormat.Json));
        byte[] after=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(r.After,EventLogFormat.Json));
        using var cmd=Command(db,tx,"""
            INSERT INTO log_save_reason_evidence(event_id,group_id,channel_id,character_id,ownership_epoch,base_revision,
                save_revision,stage,before_hash,after_hash,transaction_id,ledger_id)
            VALUES(@event,@group,@channel,@char,@epoch,@base,@revision,@stage,@before,@after,@transaction,@ledger)
            ON DUPLICATE KEY UPDATE event_id=event_id
            """,("@event",e.EventId.ToString("D")),("@group",s.GroupId),("@channel",s.ChannelId),
            ("@char",e.CharacterId),("@epoch",r.OwnershipEpoch),("@base",r.BaseRevision),("@revision",r.SaveRevision),
            ("@stage",(byte)r.Stage),("@before",before),("@after",after),("@transaction",r.TransactionId?.ToString("D")),("@ledger",r.LedgerId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static (string Table,(string Column,object? Value)[] Columns) EconomyFields(EventEnvelope envelope)
    {
        var e = envelope.Event;
        var s = envelope.Source;
        var change = e.Economy ?? throw new InvalidDataException("Missing economic payload.");
        var detail = EconomySql.Project(change);
        (string Column, object? Value)[] common = [
            ("event_id",e.EventId.ToString("D")),("transaction_id",change.TransactionId.ToString("D")),
            ("occurred_utc",e.TimestampUtc.UtcDateTime),("account_id",e.AccountId),("character_id",e.CharacterId),
            ("group_id",s.GroupId),("channel_id",s.ChannelId),("zone_id",s.ZoneId),("server_role",(byte)s.Role),
            ("category",(ushort)e.Category),("event_kind",(ushort)e.Kind),("result",(ushort)e.Result),
            ("asset_version",change.Version),("reference_id",change.ReferenceId)
        ];
        return (detail.Table,common.Concat(detail.Details).ToArray());
    }

    private static async Task InsertEconomyAsync(MySqlConnection db, MySqlTransaction tx, EventEnvelope envelope, CancellationToken ct)
    {
        var detail=EconomyFields(envelope);
        var columns=detail.Columns;
        // Mapping comes exclusively from EconomySql and this fixed column list.
        var sql = $"INSERT INTO {detail.Table} ({string.Join(",",columns.Select(x => x.Column))}) VALUES ({string.Join(",",columns.Select(x => "@" + x.Column))}) ON DUPLICATE KEY UPDATE event_id=event_id";
        using var cmd = Command(db,tx,sql,columns.Select(x => ("@" + x.Column,x.Value)).ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
