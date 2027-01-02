using Game.SchemaCompatibility;
using System.Globalization;
using MySqlConnector;

namespace Game.LogServer;

// Runtime archive and inspection access is strictly read-only.
internal static class LogDbReadAccess
{
    private static MySqlCommand Cmd(MySqlConnection db,string sql,params (string,object)[] args)
    {
        var cmd=new MySqlCommand(sql,db);
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
    private static async Task Execute(MySqlConnection db,string sql,CancellationToken ct)
    {
        using var cmd=Cmd(db,sql);await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
    internal static async Task<MySqlConnection> Open(CollectorOptions opt,CancellationToken ct,bool readOnly=true)
    {
        if(!readOnly)throw new InvalidOperationException("Runtime maintenance is read-only.");
        if(string.IsNullOrWhiteSpace(opt.ExpectedDatabase))throw new InvalidDataException("ExpectedDatabase required.");
        var raw=Environment.GetEnvironmentVariable($"MMORPG_LOGDB_{opt.ScopeFolder.ToUpperInvariant()}_READONLY_CONNECTION")
            ??throw new InvalidDataException("Dedicated maintenance connection missing.");
        var cs=new MySqlConnectionStringBuilder(raw){Pooling=false,PersistSecurityInfo=false,ConnectionTimeout=10,DefaultCommandTimeout=0,AllowLoadLocalInfile=false};
        if(cs.Database!=opt.ExpectedDatabase)throw new InvalidDataException("Database name mismatch.");
        var db=new MySqlConnection(cs.ConnectionString);
        try
        {
            await db.OpenAsync(ct).ConfigureAwait(false);
            await Execute(db,"SET SESSION TRANSACTION READ ONLY",ct);
            int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
            using(var command=Cmd(db,"SELECT DATABASE(),singleton,scope_kind,group_id,schema_version FROM log_scope"))
            using(var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if(!await reader.ReadAsync(ct).ConfigureAwait(false)||!MySqlSchemaCase.Matches(reader.GetString(0),opt.ExpectedDatabase,caseMode)||
                    reader.GetInt32(1)!=1||reader.GetString(2)!=opt.Scope||reader.GetInt32(3)!=opt.GroupId||
                    reader.GetInt32(4)!=1||await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new InvalidDataException("Scope identity mismatch.");
            }
            return db;
        }
        catch {await db.DisposeAsync().ConfigureAwait(false);throw;}
    }
    internal static async Task<LogDbPartitionPlan.Boundary[]> ReadLayout(MySqlConnection db,string table,CancellationToken ct,string partitionColumn="occurred_utc")
    {
        using var cmd=Cmd(db,"SELECT partition_name,partition_method,partition_expression,partition_description FROM information_schema.partitions WHERE table_schema=DATABASE() AND table_name=@table ORDER BY partition_ordinal_position",("@table",table));
        using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);var result=new List<LogDbPartitionPlan.Boundary>();
        while(await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if(reader.IsDBNull(0))return [];
            string name=reader.GetString(0),method=reader.GetString(1),expression=reader.GetString(2).Replace("`","").Trim(),description=reader.GetString(3);
            if(method!="RANGE COLUMNS"||expression!=partitionColumn)throw new InvalidDataException("Unexpected partition expression.");
            DateOnly? boundary=null;
            if(description!="MAXVALUE")
            {
                string v=description.Trim((char)39);
                if(!DateTime.TryParseExact(v,new[]{"yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-dd HH:mm:ss.ffffff"},CultureInfo.InvariantCulture,DateTimeStyles.None,out var d)||d.TimeOfDay!=TimeSpan.Zero)
                    throw new InvalidDataException("Unexpected partition boundary.");
                boundary=DateOnly.FromDateTime(d);
            }
            result.Add(new(name,boundary));
        }
        return result.ToArray();
    }
}
