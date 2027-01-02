using System.Text;
using MySqlConnector;
using Core.EventLog;

namespace Game.LogServer;

// Fixed SQL identifiers, parameterized values, bounded statements. No temporary tables,
// extra database permissions, autocommit, multi-statements or independent retries.
internal static class MySqlBatchWriter
{
    internal const int MaxRows=128;
    internal const int ApproximateByteBudget=512*1024;
    private static readonly string[] RawColumns="event_id,event_version,occurred_utc,category,event_kind,result,server_role,group_id,channel_id,zone_id,instance_id,run_id,account_id,character_id,session_id,correlation_id,transport_session_id,currency_transaction_id,currency_id,currency_delta,balance_before,balance_after,balance_version,payload,payload_hash".Split(',');
    internal static LogRow[] UniqueRows(IReadOnlyList<LogRow> rows)
    {
        var unique=new Dictionary<Guid,LogRow>();
        foreach(var row in rows)
        {
            var id=row.Envelope.Event.EventId;
            if(unique.TryGetValue(id,out var old))
            {
                if(!old.Hash.SequenceEqual(row.Hash))throw new InvalidDataException("Event ID payload conflict within batch.");
            }
            else unique.Add(id,row);
        }
        // Stable lock order across concurrently replayed files.
        return unique.Values.OrderBy(x=>x.Envelope.Event.EventId.ToString("D"),StringComparer.Ordinal).ToArray();
    }
    internal static IEnumerable<LogRow[]> Chunks(IEnumerable<LogRow> rows)
    {
        var chunk=new List<LogRow>(MaxRows);
        long size=0;
        foreach(var row in rows)
        {
            long estimated=2L*row.Payload.Length+1024; // escaped JSON and fixed field/SQL allowance
            if(chunk.Count>0&&(chunk.Count>=MaxRows||size+estimated>ApproximateByteBudget))
            {
                yield return chunk.ToArray();chunk.Clear();size=0;
            }
            // A large single record remains supported by existing MaxEventSizeKB.
            chunk.Add(row);size+=estimated;
        }
        if(chunk.Count>0)yield return chunk.ToArray();
    }
    private static object?[] RawValues(LogRow row)
    {
        var e=row.Envelope.Event;var s=row.Envelope.Source;
        return [
            e.EventId.ToString("D"),row.Envelope.EventVersion,e.TimestampUtc.UtcDateTime,
            e.Category.ToString(),e.Kind.ToString(),e.Result.ToString(),s.ServerRole,
            s.GroupId,s.ChannelId,s.ZoneId,s.InstanceId,s.RunId.ToString("D"),e.AccountId,e.CharacterId,
            e.SessionId?.ToString("D"),e.CorrelationId?.ToString("D"),e.TransportSessionId,
            e.Currency?.TransactionId.ToString("D"),e.Currency?.CurrencyId,e.Currency?.Delta,
            e.Currency?.BalanceBefore,e.Currency?.BalanceAfter,e.Currency?.BalanceVersion,
            Encoding.UTF8.GetString(row.Payload),row.Hash
        ];
    }
    private static async Task InsertAsync(MySqlConnection db,MySqlTransaction tx,string table,string[] columns,
        IReadOnlyList<object?[]> values,CancellationToken ct)
    {
        if(values.Count is <1 or >MaxRows||values.Any(v=>v.Length!=columns.Length))
            throw new InvalidDataException("Invalid SQL batch shape.");
        // Table/column names originate only from RawColumns and EconomySql's static mapping.
        if(table!="log_events"&&!NumericProjectionColumns.Details.ContainsKey(table))
            throw new InvalidDataException("Unknown batch table.");
        using var cmd=new MySqlCommand("",db,tx);
        var tuples=new string[values.Count];
        for(int i=0;i<values.Count;i++)
        {
            var names=new string[columns.Length];
            for(int j=0;j<columns.Length;j++)
            {
                string name=$"@v{i}_{j}";
                names[j]=name;cmd.Parameters.AddWithValue(name,values[i][j]??DBNull.Value);
            }
            tuples[i]="("+string.Join(",",names)+")";
        }
        cmd.CommandText=$"INSERT INTO {table} ({string.Join(",",columns)}) VALUES {string.Join(",",tuples)} ON DUPLICATE KEY UPDATE event_id=event_id";
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task VerifyRawAsync(MySqlConnection db,MySqlTransaction tx,LogRow[] rows,int group,CancellationToken ct)
    {
        var expected=rows.ToDictionary(r=>r.Envelope.Event.EventId.ToString("D"),r=>r.Hash,StringComparer.Ordinal);
        using var cmd=new MySqlCommand("",db,tx);
        string ids=BindIds(cmd,expected.Keys);
        cmd.CommandText=$"SELECT event_id,payload_hash,group_id FROM log_events WHERE event_id IN ({ids}) ORDER BY event_id FOR UPDATE";
        using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            string id=reader.GetString(0);
            if(!expected.Remove(id,out var hash)||!hash.SequenceEqual((byte[])reader.GetValue(1))||reader.GetInt32(2)!=group)
                throw new InvalidDataException("Event ID payload conflict.");
        }
        if(expected.Count!=0)throw new InvalidDataException("Missing canonical batch events.");
    }
    internal static string BindIds(MySqlCommand cmd,IEnumerable<string> ids)
    {
        var names=new List<string>();
        foreach(string id in ids)
        {
            string name="@id"+names.Count;
            names.Add(name);cmd.Parameters.AddWithValue(name,id);
        }
        if(names.Count is <1 or >MaxRows)throw new InvalidDataException("Invalid ID batch size.");
        return string.Join(",",names);
    }
    internal static async Task<int> WriteAsync(MySqlConnection db,MySqlTransaction tx,LogRow[] rows,int group,bool numeric,CancellationToken ct)
    {
        int commands=0;
        foreach(var chunk in Chunks(rows))
        {
            ct.ThrowIfCancellationRequested();
            await InsertAsync(db,tx,"log_events",RawColumns,chunk.Select(RawValues).ToArray(),ct);
            await VerifyRawAsync(db,tx,chunk,group,ct);
            commands+=2;
            if(numeric)
            {
                await NumericLogProjection.InsertReceiptBatchAsync(db,tx,chunk.Select(x=>x.Envelope.Event.EventId.ToString("D")).ToArray(),ct);
                commands+=2;
            }
            var economy=chunk.Where(x=>x.Envelope.Event.Economy!=null).Select(x=>MySqlLogStore.EconomyFields(x.Envelope)).GroupBy(x=>x.Table,StringComparer.Ordinal);
            foreach(var route in economy.OrderBy(x=>x.Key,StringComparer.Ordinal))
            {
                var entries=route.ToArray();var columns=entries[0].Columns.Select(x=>x.Column).ToArray();
                if(entries.Any(e=>!columns.SequenceEqual(e.Columns.Select(x=>x.Column))))throw new InvalidDataException("Inconsistent economy batch mapping.");
                await InsertAsync(db,tx,route.Key,columns,entries.Select(e=>e.Columns.Select(x=>x.Value).ToArray()).ToArray(),ct);
                commands++;
                if(numeric)
                {
                    await NumericLogProjection.InsertDetailBatchAsync(db,tx,route.Key,entries.Select(e=>(string)e.Columns[0].Value!).ToArray(),ct);
                    commands+=2;
                }
            }
        }
        return commands;
    }
}
