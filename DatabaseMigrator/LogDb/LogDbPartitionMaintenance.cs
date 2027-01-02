using Game.SchemaCompatibility;
using Core.Data;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Game.LogServer;

// Operator explicitly takes all writers offline, backs up the dedicated LogDB, then runs one operation.
// DDL auto-commits. Never auto-retry a partially prepared/extended database. No destructive cleanup.
internal static class LogDbPartitionMaintenance
{
    private static MySqlCommand Cmd(MySqlConnection db,string sql,params (string,object)[] args)
    {
        var cmd=new MySqlCommand(sql,db);
        foreach(var (name,value) in args)cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
    private static async Task<long> Number(MySqlConnection db,string sql,CancellationToken ct,params (string,object)[] args)
    {
        using var cmd=Cmd(db,sql,args);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false),CultureInfo.InvariantCulture);
    }
    private static async Task Execute(MySqlConnection db,string sql,CancellationToken ct)
    {
        using var cmd=Cmd(db,sql);await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
    internal static async Task<MySqlConnection> Open(CollectorOptions opt,CancellationToken ct,bool readOnly=false)
    {
        if(string.IsNullOrWhiteSpace(opt.ExpectedDatabase))throw new InvalidDataException("ExpectedDatabase required.");
        var raw=Environment.GetEnvironmentVariable($"MMORPG_LOGDB_{opt.ScopeFolder.ToUpperInvariant()}_{(readOnly?"READONLY":"DBA")}_CONNECTION")
            ??throw new InvalidDataException("Dedicated maintenance connection missing.");
        var cs=new MySqlConnectionStringBuilder(raw){Pooling=false,PersistSecurityInfo=false,ConnectionTimeout=10,DefaultCommandTimeout=0,AllowLoadLocalInfile=false};
        if(cs.Database!=opt.ExpectedDatabase)throw new InvalidDataException("Database name mismatch.");
        var db=new MySqlConnection(cs.ConnectionString);
        try
        {
            await db.OpenAsync(ct).ConfigureAwait(false);
            if(readOnly)await Execute(db,"SET SESSION TRANSACTION READ ONLY",ct);
            int caseMode=await MySqlSchemaCase.ModeAsync(db,ct);
            using(var command=Cmd(db,"SELECT DATABASE(),singleton,scope_kind,group_id,schema_version FROM log_scope"))
            using(var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if(!await reader.ReadAsync(ct).ConfigureAwait(false)||!MySqlSchemaCase.Matches(reader.GetString(0),opt.ExpectedDatabase,caseMode)||
                    reader.GetInt32(1)!=1||reader.GetString(2)!=opt.Scope||reader.GetInt32(3)!=opt.GroupId||
                    reader.GetInt32(4)!=1||await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new InvalidDataException("Scope identity mismatch.");
            }
            if(readOnly)return db;
            string key="MMOLog:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cs.Database.ToUpperInvariant())))[..48];
            if(await Number(db,"SELECT GET_LOCK(@name,0)",ct,("@name",key))!=1)
                throw new InvalidDataException("LogDB maintenance lock unavailable.");
            return db;
        }
        catch {await db.DisposeAsync().ConfigureAwait(false);throw;}
    }
    private static async Task<bool> Exists(MySqlConnection db,string table,CancellationToken ct)=>
        await Number(db,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@table AND table_type='BASE TABLE'",ct,("@table",table))==1;
    private static async Task<long> KeyCount(MySqlConnection db,string table,CancellationToken ct)=>
        await Number(db,"SELECT COUNT(DISTINCT index_name) FROM information_schema.statistics WHERE table_schema=DATABASE() AND table_name=@table AND non_unique=0",ct,("@table",table));
    private static async Task<string[]> IndexColumns(MySqlConnection db,string table,string index,CancellationToken ct)
    {
        using var cmd=Cmd(db,"SELECT column_name FROM information_schema.statistics WHERE table_schema=DATABASE() AND table_name=@table AND index_name=@index ORDER BY seq_in_index",("@table",table),("@index",index));
        using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);var result=new List<string>();
        while(await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if(reader.IsDBNull(0))throw new InvalidDataException("Functional index is not supported.");
            result.Add(reader.GetString(0));
        }
        return result.ToArray();
    }
    private static async Task<string[]> Columns(MySqlConnection db,string table,CancellationToken ct)
    {
        using var cmd=Cmd(db,"SELECT column_name,extra FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name=@table ORDER BY ordinal_position",("@table",table));
        using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var columns=new List<string>();
        while(await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string col=reader.GetString(0);
            if(!System.Text.RegularExpressions.Regex.IsMatch(col,@"\A[a-z][a-z0-9_]*\z")||reader.GetString(1).Length!=0)
                throw new InvalidDataException("Unexpected column or generated column.");
            columns.Add(col);
        }
        if(columns.Count==0)throw new InvalidDataException("Missing table columns.");
        return columns.ToArray();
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
    private static async Task VerifySource(MySqlConnection db,LogDbPartitionPlan.Detail t,int group,CancellationToken ct)
    {
        if(!await Exists(db,t.Table,ct)||await Exists(db,t.Backup,ct))throw new InvalidDataException("Source absent or backup already present.");
        if((await ReadLayout(db,t.Table,ct)).Length!=0||await KeyCount(db,t.Table,ct)!=1||
            !(await IndexColumns(db,t.Table,"PRIMARY",ct)).SequenceEqual(new[]{"event_id"}))
            throw new InvalidDataException("Expected original EventId primary key.");
        if(await Number(db,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@table AND engine='InnoDB'",ct,("@table",t.Table))!=1 ||
           await Number(db,"SELECT COUNT(*) FROM information_schema.triggers WHERE trigger_schema=DATABASE() AND event_object_table=@table",ct,("@table",t.Table))!=0 ||
           await Number(db,"SELECT COUNT(*) FROM information_schema.key_column_usage WHERE referenced_table_schema=DATABASE() AND referenced_table_name=@table",ct,("@table",t.Table))!=0)
            throw new InvalidDataException("Unexpected engine, trigger or incoming FK.");
        var inherited=await IndexColumns(db,t.Table,"ix_el14_group_time",ct);
        if(inherited.Length!=0&&!inherited.SequenceEqual(new[]{"group_id","occurred_utc","event_id"}))
            throw new InvalidDataException("Source index name collision.");
        // Source is canonical only if every row matches the existing immutable EventId envelope.
        // Scope, timestamp and identity are tested before a partitioned projection can lose its FK.
        string resultRule=t.Category=="EquipmentEnhance"
            ? "NOT ((e.result='Success' AND p.result=0) OR (e.result='Rejected' AND p.result=3))"
            : "(e.result<>'Success' OR p.result<>0)";
        string query=$"""
            SELECT COUNT(*) FROM `{t.Table}` p LEFT JOIN log_events e ON e.event_id=p.event_id
            WHERE e.event_id IS NULL OR p.group_id<>@group OR e.group_id<>@group OR e.event_version<>2
               OR e.category<>@category OR {resultRule}
               OR p.occurred_utc<>e.occurred_utc OR p.channel_id<>e.channel_id OR p.zone_id<>e.zone_id
               OR NOT(p.account_id <=> e.account_id) OR NOT(p.character_id <=> e.character_id)
            """;
        if(await Number(db,query,ct,("@group",group),("@category",t.Category))!=0)
            throw new InvalidDataException("Source projection/envelope conflict; migration refused.");
    }
    private static async Task VerifyShadow(MySqlConnection db,LogDbPartitionPlan.Detail t,DateOnly start,DateOnly end,CancellationToken ct)
    {
        if(!await Exists(db,t.Shadow,ct)||
            !(await ReadLayout(db,t.Shadow,ct)).SequenceEqual(LogDbPartitionPlan.Boundaries(t,start,end))||
            await KeyCount(db,t.Shadow,ct)!=1||
            !(await IndexColumns(db,t.Shadow,"PRIMARY",ct)).SequenceEqual(new[]{"event_id","occurred_utc"})||
            !(await IndexColumns(db,t.Shadow,"ix_el14_group_time",ct)).SequenceEqual(new[]{"group_id","occurred_utc","event_id"})||
            await Number(db,"SELECT COUNT(*) FROM information_schema.key_column_usage WHERE table_schema=DATABASE() AND table_name=@table AND referenced_table_name IS NOT NULL",ct,("@table",t.Shadow))!=0)
            throw new InvalidDataException("Shadow layout/keys mismatch.");
        if(await Number(db,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@table AND engine='InnoDB'",ct,("@table",t.Shadow))!=1||
           await Number(db,"SELECT COUNT(*) FROM information_schema.triggers WHERE trigger_schema=DATABASE() AND event_object_table=@table",ct,("@table",t.Shadow))!=0||
           await Number(db,"""
                SELECT COUNT(*) FROM information_schema.columns a
                LEFT JOIN information_schema.columns b ON a.table_schema=b.table_schema AND b.table_name=@shadow AND b.column_name=a.column_name
                WHERE a.table_schema=DATABASE() AND a.table_name=@source AND
                (b.column_name IS NULL OR a.column_type<>b.column_type OR a.is_nullable<>b.is_nullable
                 OR NOT(a.column_default <=> b.column_default) OR NOT(a.character_set_name <=> b.character_set_name)
                 OR NOT(a.collation_name <=> b.collation_name) OR a.extra<>b.extra)
                """,ct,("@shadow",t.Shadow),("@source",t.Table))!=0)
            throw new InvalidDataException("Shadow engine, triggers or column signature mismatch.");
        var cols=await Columns(db,t.Table,ct);
        if(!cols.SequenceEqual(await Columns(db,t.Shadow,ct)))throw new InvalidDataException("Column list mismatch.");
        long source=await Number(db,$"SELECT COUNT(*) FROM `{t.Table}`",ct);
        long shadow=await Number(db,$"SELECT COUNT(*) FROM `{t.Shadow}`",ct);
        if(source!=shadow)throw new InvalidDataException("Shadow row count mismatch.");
        string differences=string.Join(" OR ",cols.Select(c=>$"NOT(a.`{c}` <=> b.`{c}`)"));
        // Count equality + source EventId PK + shadow composite PK + exact row join prove coverage,
        // including the same EventId with a different timestamp or a NULL-valued column.
        if(await Number(db,$"SELECT COUNT(*) FROM `{t.Table}` a LEFT JOIN `{t.Shadow}` b ON a.event_id=b.event_id AND a.occurred_utc=b.occurred_utc WHERE b.event_id IS NULL OR {differences}",ct)!=0)
            throw new InvalidDataException("Shadow content mismatch.");
        Console.WriteLine($"Verified {t.Table}: {source} rows; {(t.Daily?"daily":"monthly")} UTC.");
    }
    internal static void Plan(CollectorOptions opt,DateOnly start,DateOnly end)
    {
        if(opt.GroupId<=0||string.IsNullOrWhiteSpace(opt.ExpectedDatabase))throw new InvalidDataException("Group LogDB with ExpectedDatabase required.");
        LogDbPartitionPlan.Validate(start,end);
        Console.WriteLine("-- Preview only. Use prepare/activate commands; do not execute blindly.");
        Console.WriteLine("-- Original log_events, log_scope, checkpoints and save-reason evidence stay unpartitioned.");
        foreach(var t in LogDbPartitionPlan.Tables)
        {
            Console.WriteLine(LogDbPartitionPlan.CreateShadow(t)+";");
            Console.WriteLine(LogDbPartitionPlan.ChangeShadowKeys(t,true)+";");
            Console.WriteLine(LogDbPartitionPlan.PartitionShadow(t,start,end)+";");
            Console.WriteLine($"INSERT INTO `{t.Shadow}` SELECT * FROM `{t.Table}`;");
        }
        Console.WriteLine("-- After all row comparisons pass, planned atomic rename:");
        Console.WriteLine(LogDbPartitionPlan.ActivateSql()+";");
    }
    internal static async Task InspectAsync(CollectorOptions opt,CancellationToken ct)
    {
        await using var db=await Open(opt,ct,readOnly:true).ConfigureAwait(false);
        var tables=new List<string>{"log_events","log_file_checkpoints"};
        if(opt.GroupId>0)tables.AddRange(LogDbPartitionPlan.Tables.SelectMany(t=>new[]{t.Table,t.Shadow,t.Backup}));
        foreach(string table in tables)
        {
            using var cmd=Cmd(db,"SELECT partition_name,partition_description,table_rows FROM information_schema.partitions WHERE table_schema=DATABASE() AND table_name=@table ORDER BY partition_ordinal_position",("@table",table));
            using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            bool found=false;
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                found=true;
                string name=reader.IsDBNull(0)?"unpartitioned":reader.GetString(0);
                string bound=reader.IsDBNull(1)?"-":reader.GetString(1);
                string rows=reader.IsDBNull(2)?"unknown":Convert.ToString(reader.GetValue(2),CultureInfo.InvariantCulture)??"unknown";
                Console.WriteLine($"{table} {name} less-than={bound} estimated-rows={rows}");
            }
            if(!found)Console.WriteLine($"{table}: absent");
        }
    }
    internal static async Task RunAsync(CollectorOptions opt,string mode,DateOnly start,DateOnly end,CancellationToken ct)
    {
        if(mode!="indexes")
        {
            if(opt.GroupId<=0)throw new InvalidDataException("Only group LogDB projections are partitioned.");
            LogDbPartitionPlan.Validate(start,end);
        }
        await using var db=await Open(opt,ct).ConfigureAwait(false);
        if(await KeyCount(db,"log_events",ct)!=1||
           !(await IndexColumns(db,"log_events","PRIMARY",ct)).SequenceEqual(new[]{"event_id"})||
           (await ReadLayout(db,"log_events",ct)).Length!=0||
           await Number(db,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='log_events' AND engine='InnoDB'",ct)!=1)
            throw new InvalidDataException("Canonical EventId registry must remain unpartitioned.");
        if(opt.GroupId>0 && await Number(db,"SELECT COUNT(*) FROM log_schema_features WHERE feature_name='economy' AND feature_version=2",ct)!=1)
            throw new InvalidDataException("Economy schema marker missing.");
        if(mode=="indexes")
        {
            if(!await Exists(db,"log_events",ct)||(opt.GroupId>0&&
                !await AllProjectionsExist(db,ct)))throw new InvalidDataException("LogDB tables missing.");
            await EnsureIndex(db,"log_events","ix_el14_group_time",new[]{"group_id","occurred_utc","event_id"},ct);
            await EnsureIndex(db,"log_events","ix_el14_group_category_time",new[]{"group_id","category","occurred_utc","event_id"},ct);
            if(opt.GroupId>0)
                foreach(var t in LogDbPartitionPlan.Tables)
                    await EnsureIndex(db,t.Table,"ix_el14_group_time",new[]{"group_id","occurred_utc","event_id"},ct);
            return;
        }
        if(mode=="extend")
        {
            // Validate all active calendars before any DDL; later failures leave prior extensions intact.
            var plans=new List<string>();
            foreach(var t in LogDbPartitionPlan.Tables)
            {
                var layout=await ReadLayout(db,t.Table,ct);
                if(layout.Length<3||layout[0].Name!="p_before"||layout[^1]!=new LogDbPartitionPlan.Boundary("p_future",null)||
                    layout[0].LessThan==null||layout[^2].LessThan==null||
                    !layout.SequenceEqual(LogDbPartitionPlan.Boundaries(t,layout[0].LessThan!.Value,layout[^2].LessThan!.Value)))
                    throw new InvalidDataException("Unexpected active partition layout.");
                DateOnly last=layout[^2].LessThan!.Value;
                if(end<=last)continue;
                // Check total calendar cap before issuing any DDL.
                _=LogDbPartitionPlan.Boundaries(t,layout[0].LessThan!.Value,end);
                plans.Add(LogDbPartitionPlan.ExtendSql(t,last,end));
            }
            foreach(string sql in plans)await Execute(db,sql,ct);
            Console.WriteLine($"Extended {plans.Count} calendars; no partition removed.");return;
        }
        if(mode is not ("prepare" or "activate"))throw new ArgumentException("Unknown operation.");
        foreach(var t in LogDbPartitionPlan.Tables)
        {
            ct.ThrowIfCancellationRequested();await VerifySource(db,t,opt.GroupId,ct);
            if(mode=="prepare"&&await Exists(db,t.Shadow,ct))throw new InvalidDataException("Shadow already exists; inspect partial migration manually.");
            if(mode=="activate")await VerifyShadow(db,t,start,end,ct);
        }
        if(mode=="activate")
        {
            // Single atomic RENAME; backups retained. Offline operator assertion is required.
            ct.ThrowIfCancellationRequested();await Execute(db,LogDbPartitionPlan.ActivateSql(),ct);
            Console.WriteLine("Partitioned projections activated; original tables retained as *_el14_plain.");return;
        }
        foreach(var t in LogDbPartitionPlan.Tables)
        {
            ct.ThrowIfCancellationRequested();
            await Execute(db,LogDbPartitionPlan.CreateShadow(t),ct);
            // CREATE TABLE LIKE copies indexes/columns but not foreign key definitions.
            var inherited=await IndexColumns(db,t.Shadow,"ix_el14_group_time",ct);
            if(inherited.Length!=0&&!inherited.SequenceEqual(new[]{"group_id","occurred_utc","event_id"}))
                throw new InvalidDataException("Inherited index name collision.");
            await Execute(db,LogDbPartitionPlan.ChangeShadowKeys(t,inherited.Length==0),ct);
            await Execute(db,LogDbPartitionPlan.PartitionShadow(t,start,end),ct);
            string cols=string.Join(",",(await Columns(db,t.Table,ct)).Select(c=>$"`{c}`"));
            await Execute(db,$"INSERT INTO `{t.Shadow}` ({cols}) SELECT {cols} FROM `{t.Table}`",ct);
            await VerifyShadow(db,t,start,end,ct);
        }
        Console.WriteLine("Shadow preparation complete. Original projections unchanged; separately activate after backup and review.");
    }
    private static async Task<bool> AllProjectionsExist(MySqlConnection db,CancellationToken ct)
    {
        foreach(var t in LogDbPartitionPlan.Tables)if(!await Exists(db,t.Table,ct))return false;
        return true;
    }
    private static async Task EnsureIndex(MySqlConnection db,string table,string name,string[] columns,CancellationToken ct)
    {
        var old=await IndexColumns(db,table,name,ct);
        if(old.Length!=0)
        {
            if(!old.SequenceEqual(columns))throw new InvalidDataException("Index name collision.");
            Console.WriteLine($"Already exists: {table}.{name}");return;
        }
        await Execute(db,$"ALTER TABLE `{table}` ADD INDEX `{name}` ({string.Join(",",columns.Select(c=>$"`{c}`"))})",ct);
        Console.WriteLine($"Added: {table}.{name}");
    }
}
