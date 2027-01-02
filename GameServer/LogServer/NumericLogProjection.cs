using System.Globalization;
using MySqlConnector;

namespace Game.LogServer;

// Legacy raw events remain the durable canonical source; receipts and numeric details
// share the exact same transaction as the file checkpoint.
internal static class NumericLogProjection
{
    internal const string GuidPattern = "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$";
    internal const string ReceiptColumns = "event_id,payload_hash,group_id,event_version,category,result,occurred_utc,log_date,created_utc,account_id,character_id,channel_id,zone_id";
    internal const string ReceiptValues = "UNHEX(REPLACE(e.event_id,'-','')),e.payload_hash,e.group_id,e.event_version,e.category,e.result,e.occurred_utc,DATE(e.occurred_utc),e.ingested_utc,e.account_id,e.character_id,e.channel_id,e.zone_id";
    internal const string ReceiptMatch = "r.payload_hash=e.payload_hash AND r.group_id=e.group_id AND r.event_version=e.event_version AND r.category=e.category AND r.result=e.result AND r.occurred_utc=e.occurred_utc AND r.log_date=DATE(e.occurred_utc) AND r.created_utc=e.ingested_utc AND r.account_id <=> e.account_id AND r.character_id <=> e.character_id AND r.channel_id=e.channel_id AND r.zone_id=e.zone_id";
    internal const string ReceiptJoin = "r.event_id=UNHEX(REPLACE(e.event_id,'-',''))";
    internal static MySqlCommand Cmd(MySqlConnection db, MySqlTransaction? tx, string sql, params (string,object)[] args)
    {
        var cmd=new MySqlCommand(sql,db,tx);
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
    internal static async Task<long> Number(MySqlConnection db,MySqlTransaction? tx,string sql,CancellationToken ct,params (string,object)[] args)
    {
        using var cmd=Cmd(db,tx,sql,args);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);
    }
    internal static async Task Execute(MySqlConnection db,MySqlTransaction? tx,string sql,CancellationToken ct,params (string,object)[] args)
    {
        using var cmd=Cmd(db,tx,sql,args);await cmd.ExecuteNonQueryAsync(ct);
    }
    internal static Task<long> Exists(MySqlConnection db,MySqlTransaction? tx,string table,CancellationToken ct)=>
        Number(db,tx,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@table",ct,("@table",table));
    internal static IEnumerable<string> Tables(int group)=>new[]{"log_numeric_state","log_event_receipts"}.Concat(group>0?NumericProjectionColumns.Details.Keys.Select(x=>x+"_numeric"):Enumerable.Empty<string>());
    internal static async Task<bool> IsReadyAsync(MySqlConnection db,MySqlTransaction? tx,int group,CancellationToken ct)
    {
        if(await Exists(db,tx,"log_numeric_state",ct)==0)
        {
            // State is created first. Visible orphan tables indicate manual damage.
            if(await Exists(db,tx,"log_event_receipts",ct)!=0)
                throw new InvalidDataException("Numeric state missing.");
            return false;
        }
        if(await Number(db,tx,"SELECT COUNT(*) FROM log_numeric_state WHERE singleton=1 AND feature_version=1 AND group_id=@group",ct,("@group",group))!=1)
            throw new InvalidDataException("Numeric LogDB migration incomplete or scope mismatch.");
        return true;
    }
    private static string SelectValue(string col)=>col=="transaction_id"?"UNHEX(REPLACE(p.transaction_id,'-',''))":"p."+col;
    private static string DetailJoin(string table)=>$" FROM {table} p JOIN log_event_receipts r ON r.event_id=UNHEX(REPLACE(p.event_id,'-','')) AND r.occurred_utc=p.occurred_utc AND r.group_id=p.group_id";
    private static string DetailMatch(string table)=>"n.created_utc=r.created_utc AND "+string.Join(" AND ",NumericProjectionColumns.Details[table].Select(c=>$"n.{c} <=> {SelectValue(c)}"));
    internal static string DetailInsert(string table,bool single)
    {
        var cols=NumericProjectionColumns.Details[table];
        return $"INSERT INTO {table}_numeric(log_id,log_date,created_utc,{string.Join(",",cols)}) SELECT r.log_id,r.log_date,r.created_utc,{string.Join(",",cols.Select(SelectValue))}"+DetailJoin(table)+(single?" WHERE p.event_id=@event ON DUPLICATE KEY UPDATE log_id=VALUES(log_id)":"");
    }
    internal static string DetailVerified(string table,bool single)=>"SELECT COUNT(*)"+DetailJoin(table)+$" JOIN {table}_numeric n ON n.log_id=r.log_id AND n.log_date=r.log_date WHERE "+DetailMatch(table)+(single?" AND p.event_id=@event":"");
    internal static async Task InsertReceiptAsync(MySqlConnection db,MySqlTransaction tx,string eventId,CancellationToken ct)
    {
        await Execute(db,tx,$"INSERT INTO log_event_receipts({ReceiptColumns}) SELECT {ReceiptValues} FROM log_events e WHERE e.event_id=@event ON DUPLICATE KEY UPDATE event_id=VALUES(event_id)",ct,("@event",eventId));
        if(await Number(db,tx,$"SELECT COUNT(*) FROM log_events e JOIN log_event_receipts r ON {ReceiptJoin} WHERE e.event_id=@event AND {ReceiptMatch}",ct,("@event",eventId))!=1)
            throw new InvalidDataException("Numeric receipt conflict.");
    }
    internal static async Task InsertDetailAsync(MySqlConnection db,MySqlTransaction tx,string table,string eventId,CancellationToken ct)
    {
        await Execute(db,tx,DetailInsert(table,true),ct,("@event",eventId));
        if(await Number(db,tx,DetailVerified(table,true),ct,("@event",eventId))!=1)
            throw new InvalidDataException("Numeric detail conflict.");
    }
    internal static async Task InsertReceiptBatchAsync(MySqlConnection db,MySqlTransaction tx,string[] ids,CancellationToken ct)
    {
        using(var insert=Cmd(db,tx,""))
        {
            string list=MySqlBatchWriter.BindIds(insert,ids);
            insert.CommandText=$"INSERT INTO log_event_receipts({ReceiptColumns}) SELECT {ReceiptValues} FROM log_events e WHERE e.event_id IN ({list}) ORDER BY e.event_id ON DUPLICATE KEY UPDATE event_id=VALUES(event_id)";
            await insert.ExecuteNonQueryAsync(ct);
        }
        using var check=Cmd(db,tx,"");
        string filter=MySqlBatchWriter.BindIds(check,ids);
        check.CommandText=$"SELECT COUNT(*) FROM log_events e JOIN log_event_receipts r ON {ReceiptJoin} WHERE e.event_id IN ({filter}) AND {ReceiptMatch}";
        if(Convert.ToInt64(await check.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)!=ids.Length)
            throw new InvalidDataException("Numeric receipt batch conflict.");
    }
    internal static async Task InsertDetailBatchAsync(MySqlConnection db,MySqlTransaction tx,string table,string[] ids,CancellationToken ct)
    {
        using(var insert=Cmd(db,tx,""))
        {
            string list=MySqlBatchWriter.BindIds(insert,ids);
            insert.CommandText=DetailInsert(table,false)+$" WHERE p.event_id IN ({list}) ORDER BY r.log_id ON DUPLICATE KEY UPDATE log_id=VALUES(log_id)";
            await insert.ExecuteNonQueryAsync(ct);
        }
        using var check=Cmd(db,tx,"");
        string filter=MySqlBatchWriter.BindIds(check,ids);
        check.CommandText=DetailVerified(table,false)+$" AND p.event_id IN ({filter})";
        if(Convert.ToInt64(await check.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)!=ids.Length)
            throw new InvalidDataException("Numeric detail batch conflict.");
    }
}
