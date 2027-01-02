using System.Globalization;
using MySqlConnector;
using static Game.LogServer.NumericLogProjection;

namespace Game.LogServer;

// All schema and backfill operations are compiled only into DatabaseMigrator.
internal static class NumericLogMigration
{
    private static async Task VerifyLegacyAsync(MySqlConnection db,CollectorOptions opt,CancellationToken ct)
    {
        if(await Number(db,null,"SELECT COUNT(*) FROM log_events WHERE group_id<>@group OR event_id NOT REGEXP @guid",ct,("@group",opt.GroupId),("@guid",GuidPattern))!=0)
            throw new InvalidDataException("Legacy scope/UUID mismatch.");
        if(opt.GroupId==0)return;
        if(await Number(db,null,"SELECT COUNT(*) FROM log_schema_features WHERE feature_name='economy' AND feature_version=2",ct)!=1)
            throw new InvalidDataException("Economy migration required.");
        foreach(var t in LogDbPartitionPlan.Tables)
        {
            string resultRule=t.Category=="EquipmentEnhance"?"NOT ((e.result='Success' AND p.result=0) OR (e.result='Rejected' AND p.result=3))":"(e.result<>'Success' OR p.result<>0)";
            if(await Number(db,null,$"""
                SELECT COUNT(*) FROM {t.Table} p LEFT JOIN log_events e ON e.event_id=p.event_id
                WHERE e.event_id IS NULL OR p.group_id<>@group OR e.group_id<>@group OR e.event_version<>2
                   OR e.category<>@category OR {resultRule} OR p.transaction_id NOT REGEXP @guid
                   OR p.occurred_utc<>e.occurred_utc OR p.channel_id<>e.channel_id OR p.zone_id<>e.zone_id
                   OR NOT(p.account_id <=> e.account_id) OR NOT(p.character_id <=> e.character_id)
                """,ct,("@group",opt.GroupId),("@category",t.Category),("@guid",GuidPattern))!=0)
                throw new InvalidDataException("Legacy projection identity mismatch.");
            if(await Number(db,null,$"SELECT COUNT(*) FROM {t.Table}",ct)!=await Number(db,null,"SELECT COUNT(*) FROM log_events WHERE event_version=2 AND category=@category",ct,("@category",t.Category)))
                throw new InvalidDataException("Legacy projection count mismatch.");
            if(await Number(db,null,$"SELECT COUNT(*) FROM log_events e WHERE e.event_version=2 AND e.category=@category AND NOT EXISTS (SELECT 1 FROM {t.Table} p WHERE p.event_id=e.event_id AND p.occurred_utc=e.occurred_utc)",ct,("@category",t.Category))!=0)
                throw new InvalidDataException("Legacy projection missing.");
        }
    }
    internal static async Task VerifyAsync(MySqlConnection db,CollectorOptions opt,CancellationToken ct)
    {
        await VerifyLegacyAsync(db,opt,ct);
        long count=await Number(db,null,"SELECT COUNT(*) FROM log_events",ct);
        if(count!=await Number(db,null,"SELECT COUNT(*) FROM log_event_receipts",ct)||count!=await Number(db,null,$"SELECT COUNT(*) FROM log_events e JOIN log_event_receipts r ON {ReceiptJoin} WHERE {ReceiptMatch}",ct))
            throw new InvalidDataException("Receipt verification failed.");
        if(opt.GroupId>0)
            foreach(var t in LogDbPartitionPlan.Tables)
            {
                var layout=await LogDbPartitionMaintenance.ReadLayout(db,t.Table+"_numeric",ct,"log_date");
                if(layout.Length<3||layout[0].LessThan is not DateOnly start||layout[^2].LessThan is not DateOnly end||
                    !layout.SequenceEqual(LogDbPartitionPlan.Boundaries(t,start,end)))
                    throw new InvalidDataException("Numeric partition layout mismatch.");
                long rows=await Number(db,null,$"SELECT COUNT(*) FROM {t.Table}",ct);
                if(rows!=await Number(db,null,$"SELECT COUNT(*) FROM {t.Table}_numeric",ct)||rows!=await Number(db,null,DetailVerified(t.Table,false),ct))
                    throw new InvalidDataException("Detail verification failed.");
                Console.WriteLine($"{t.Table}_numeric: {rows} verified.");
            }
        Console.WriteLine($"Receipts: {count} verified.");
    }
    internal static async Task PrepareAsync(CollectorOptions opt,DateOnly start,DateOnly end,CancellationToken ct)
    {
        LogDbPartitionPlan.Validate(start,end);
        await using var db=await LogDbPartitionMaintenance.Open(opt,ct);
        // Refuse partial attempts rather than guessing which data is safe to overwrite.
        foreach(string table in Tables(opt.GroupId))
            if(await Exists(db,null,table,ct)!=0)throw new InvalidDataException("Numeric schema already exists; inspect before retrying.");
        await VerifyLegacyAsync(db,opt,ct);
        foreach(string sql in LogDbProvisioner.Statements("004_NumericLogReceipts.sql"))await Execute(db,null,sql,ct);
        if(opt.GroupId>0)
        {
            foreach(string sql in LogDbProvisioner.Statements("005_NumericEconomyLogs.sql"))await Execute(db,null,sql,ct);
            foreach(var t in LogDbPartitionPlan.Tables)
                await Execute(db,null,$"ALTER TABLE {t.Table}_numeric PARTITION BY RANGE COLUMNS (log_date) ("+string.Join(", ",LogDbPartitionPlan.Boundaries(t,start,end).Select(x=>x.Sql))+")",ct);
        }
        await Execute(db,null,$"INSERT INTO log_event_receipts({ReceiptColumns}) SELECT {ReceiptValues} FROM log_events e ORDER BY e.ingested_utc,e.event_id",ct);
        if(opt.GroupId>0)
            foreach(var t in LogDbPartitionPlan.Tables)await Execute(db,null,DetailInsert(t.Table,false),ct);
        await VerifyAsync(db,opt,ct);
        await Execute(db,null,"INSERT INTO log_numeric_state(singleton,group_id,feature_version) VALUES(1,@group,1)",ct,("@group",opt.GroupId));
        Console.WriteLine("Numeric projection ready. Restart upgraded collectors only.");
    }
    private static async Task<List<NumericPartitionPolicy.Extension>> PlanExtensionsAsync(MySqlConnection db,CollectorOptions opt,Func<LogDbPartitionPlan.Detail,DateOnly> target,CancellationToken ct)
    {
        if(opt.GroupId<=0)throw new ArgumentException("Group LogDB required.");
        if(!await IsReadyAsync(db,null,opt.GroupId,ct))throw new InvalidDataException("Numeric schema absent.");
        var changes=new List<NumericPartitionPolicy.Extension>();
        foreach(var table in LogDbPartitionPlan.Tables)
        {
            var layout=await LogDbPartitionMaintenance.ReadLayout(db,table.Table+"_numeric",ct,"log_date");
            var extension=NumericPartitionPolicy.Plan(table,layout,target(table));
            if(extension!=null)changes.Add(extension);
        }
        return changes;
    }
    internal static async Task ExtendAsync(CollectorOptions opt,DateOnly end,CancellationToken ct)
    {
        await using var db=await LogDbPartitionMaintenance.Open(opt,ct);
        var changes=await PlanExtensionsAsync(db,opt,_=>end,ct);
        foreach(var change in changes)await Execute(db,null,change.Sql,ct);
        Console.WriteLine($"Numeric partition extensions: {changes.Count}.");
    }
    internal static async Task CoverageAsync(CollectorOptions opt,int dailyAhead,int monthlyAhead,bool apply,CancellationToken ct)
    {
        var today=DateOnly.FromDateTime(DateTime.UtcNow);
        var daily=NumericPartitionPolicy.Target(true,today,dailyAhead,monthlyAhead);
        var monthly=NumericPartitionPolicy.Target(false,today,dailyAhead,monthlyAhead);
        await using var db=await LogDbPartitionMaintenance.Open(opt,ct,!apply);
        var changes=await PlanExtensionsAsync(db,opt,t=>t.Daily?daily:monthly,ct);
        Console.WriteLine($"UTC coverage target (exclusive): gold={daily:yyyy-MM-dd}, other={monthly:yyyy-MM-dd}, changes={changes.Count}.");
        foreach(var change in changes)
        {
            Console.WriteLine($"{change.Table}: {change.CurrentEnd:yyyy-MM-dd} -> {change.TargetEnd:yyyy-MM-dd}");
            if(apply)await Execute(db,null,change.Sql,ct);
        }
        // Re-read tables after DDL; fail if partial operation or unexpected boundary remains.
        if(apply&&(await PlanExtensionsAsync(db,opt,t=>t.Daily?daily:monthly,ct)).Count!=0)
            throw new InvalidDataException("Partition coverage verification failed.");
    }
    internal static async Task InspectAsync(CollectorOptions opt,DateOnly from,DateOnly end,CancellationToken ct)
    {
        LogDbPartitionPlan.Validate(from,end);
        if(opt.GroupId<=0)throw new ArgumentException("Group LogDB required.");
        await using var db=await LogDbPartitionMaintenance.Open(opt,ct,true);
        if(!await IsReadyAsync(db,null,opt.GroupId,ct))throw new InvalidDataException("Numeric schema absent.");
        foreach(var table in LogDbPartitionPlan.Tables)
        {
            string name=table.Table+"_numeric";
            var layout=await LogDbPartitionMaintenance.ReadLayout(db,name,ct,"log_date");
            if(layout.Length<3||layout[0].LessThan is not DateOnly start||layout[^2].LessThan is not DateOnly current||
                !layout.SequenceEqual(LogDbPartitionPlan.Boundaries(table,start,current)))
                throw new InvalidDataException("Unexpected numeric partition layout.");
            Console.WriteLine($"{name}: partitions={layout.Length}, first={start:yyyy-MM-dd}, endExclusive={current:yyyy-MM-dd}");
            using(var estimate=Cmd(db,null,"SELECT table_rows FROM information_schema.partitions WHERE table_schema=DATABASE() AND table_name=@table AND partition_name='p_future'",("@table",name)))
            {
                object? count=await estimate.ExecuteScalarAsync(ct);
                Console.WriteLine($"  p_future estimated rows: {(count is null or DBNull?"unknown":Convert.ToString(count,CultureInfo.InvariantCulture))}");
            }
            // EXPLAIN does not execute the SELECT. No event payload/credentials are printed.
            using var explain=Cmd(db,null,$"EXPLAIN SELECT p.log_id,p.occurred_utc FROM {name} p WHERE p.group_id=@group AND p.log_date>=@from AND p.log_date<@end AND p.occurred_utc>=@from AND p.occurred_utc<@end",
                ("@group",opt.GroupId),("@from",from.ToDateTime(TimeOnly.MinValue)),("@end",end.ToDateTime(TimeOnly.MinValue)));
            using var reader=await explain.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                string Get(string column){int i=reader.GetOrdinal(column);return reader.IsDBNull(i)?"(none)":Convert.ToString(reader.GetValue(i),CultureInfo.InvariantCulture)??"(none)";}
                Console.WriteLine($"  EXPLAIN partitions={Get("partitions")}, index={Get("key")}, estimated rows={Get("rows")}");
            }
        }
    }
}
