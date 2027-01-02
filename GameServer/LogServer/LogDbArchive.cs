using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Core.EventLog;
using MySqlConnector;

namespace Game.LogServer;

internal static class LogDbArchive
{
    internal sealed record Candidate(LogDbPartitionPlan.Detail Detail,string Partition,DateOnly From,DateOnly To);
    internal static Candidate[] Candidates(LogDbPartitionPlan.Detail table,LogDbPartitionPlan.Boundary[] layout,LogRetentionRule rule,DateOnly today)
    {
        if(layout.Length<3||layout[0].LessThan is not DateOnly start||layout[^2].LessThan is not DateOnly end||
            !layout.SequenceEqual(LogDbPartitionPlan.Boundaries(table,start,end)))
            throw new InvalidDataException("Unexpected partition layout.");
        DateOnly cutoff=table.Daily?rule.GoldCutoff(today):rule.OtherCutoff(today);
        var candidates=new List<Candidate>();
        for(int i=1;i<layout.Length-1;i++)
        {
            var from=layout[i-1].LessThan!.Value;var to=layout[i].LessThan!.Value;
            if(to<=cutoff)candidates.Add(new(table,layout[i].Name,from,to));
        }
        return candidates.ToArray();
    }
    private static async Task<Candidate[]> LoadCandidatesAsync(MySqlConnection db,CollectorOptions opt,LogRetentionRule rule,DateOnly today,CancellationToken ct)
    {
        if(opt.GroupId<=0)return [];
        if(!await NumericLogProjection.IsReadyAsync(db,null,opt.GroupId,ct))throw new InvalidDataException("Numeric projection required for partition archive.");
        var result=new List<Candidate>();
        foreach(var t in LogDbPartitionPlan.Tables)
            result.AddRange(Candidates(t,await LogDbReadAccess.ReadLayout(db,t.Table+"_numeric",ct,"log_date"),rule,today));
        return result.ToArray();
    }
    internal static async Task PlanAsync(CollectorOptions opt,LogRetentionPolicy policy,CancellationToken ct)
    {
        var rule=policy.ForGroup(opt.GroupId);var today=DateOnly.FromDateTime(DateTime.UtcNow);
        Console.WriteLine($"Scope={opt.ScopeFolder} Enabled={policy.Enabled} GoldBefore={rule.GoldCutoff(today):yyyy-MM-dd} OtherBefore={rule.OtherCutoff(today):yyyy-MM-dd} FileBefore={rule.FileCutoff(today):yyyy-MM-dd}");
        if(opt.GroupId==0){Console.WriteLine("Global: audit-file archival only; DB partition archive is group-only.");return;}
        await using var db=await LogDbReadAccess.Open(opt,ct,true);
        var candidates=await LoadCandidatesAsync(db,opt,rule,today,ct);
        foreach(var c in candidates)Console.WriteLine($"{c.Detail.Table}_numeric {c.Partition} [{c.From:yyyy-MM-dd}, {c.To:yyyy-MM-dd})");
        Console.WriteLine($"Eligible named partitions: {candidates.Length}. No DB deletion; p_before/p_future excluded.");
    }
    private static MySqlCommand Command(MySqlConnection db,MySqlTransaction tx,string sql,Candidate c,int group)
    {
        var cmd=new MySqlCommand(sql,db,tx);
        cmd.Parameters.AddWithValue("@group",group);cmd.Parameters.AddWithValue("@category",c.Detail.Category);
        cmd.Parameters.AddWithValue("@from",c.From.ToDateTime(TimeOnly.MinValue));
        cmd.Parameters.AddWithValue("@to",c.To.ToDateTime(TimeOnly.MinValue));
        return cmd;
    }
    private static async Task<long> CountAsync(MySqlConnection db,MySqlTransaction tx,string sql,Candidate c,int group,CancellationToken ct)
    {
        using var cmd=Command(db,tx,sql,c,group);return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);
    }
    private static async Task<ArchiveSafety.DataFile> ExportAsync(MySqlConnection db,MySqlTransaction tx,string sql,
        Candidate c,int group,string dir,string name,long expected,CancellationToken ct)
    {
        using var cmd=Command(db,tx,sql,c,group);
        using var reader=await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);
        var columns=Enumerable.Range(0,reader.FieldCount).Select(i=>new ArchiveSafety.Column(reader.GetName(i),reader.GetDataTypeName(i))).ToArray();
        long rows=0,bytes=0;using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] newline=[10];
        await using(var output=new FileStream(ArchiveSafety.SafeJoin(dir,name),FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            await using(var gzip=new GZipStream(output,CompressionLevel.Optimal,true))
            {
                while(await reader.ReadAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    var values=new object?[reader.FieldCount];
                    for(int i=0;i<values.Length;i++)
                    {
                        if(reader.IsDBNull(i))continue;
                        object value=reader.GetValue(i);
                        // Persist exact UTC DATETIME microseconds without local timezone conversion.
                        values[i]=value is DateTime d?d.ToString("yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture):value;
                    }
                    byte[] data=JsonSerializer.SerializeToUtf8Bytes(values);
                    if(data.Length>16*1024*1024)throw new InvalidDataException("Archive row too large.");
                    await gzip.WriteAsync(data,ct);await gzip.WriteAsync(newline,ct);
                    sha.AppendData(data);sha.AppendData(newline);bytes=checked(bytes+data.Length+1);rows++;
                }
            }
            output.Flush(true);
        }
        if(rows!=expected)throw new InvalidDataException("Source/export row count mismatch.");
        return await ArchiveSafety.DescribeAsync(dir,name,rows,bytes,ArchiveSafety.Hex(sha.GetHashAndReset()),columns,ct);
    }
    internal static async Task ArchiveAsync(CollectorOptions opt,LogRetentionPolicy policy,string table,string partition,string output,CancellationToken ct)
    {
        if(!policy.Enabled||opt.GroupId<=0)throw new InvalidDataException("Archive policy disabled or invalid scope.");
        var today=DateOnly.FromDateTime(DateTime.UtcNow);
        await using var db=await LogDbReadAccess.Open(opt,ct,true);
        var c=(await LoadCandidatesAsync(db,opt,policy.ForGroup(opt.GroupId),today,ct))
            .SingleOrDefault(x=>x.Detail.Table+"_numeric"==table&&x.Partition==partition)
            ??throw new InvalidDataException("Partition not eligible.");
        // All identifiers come from the validated layout and fixed table routes, never arbitrary CLI SQL.
        string legacy=c.Detail.Table,numeric=legacy+"_numeric";
        string rawWhere="e.group_id=@group AND e.event_version=2 AND e.category=@category AND e.occurred_utc>=@from AND e.occurred_utc<@to";
        string receiptJoin=" JOIN log_event_receipts r ON r.event_id=UNHEX(REPLACE(e.event_id,'-',''))";
        string legacyJoin=$" JOIN {legacy} p ON p.event_id=e.event_id AND p.occurred_utc=e.occurred_utc";
        string numericJoin=$" JOIN {numeric} PARTITION ({c.Partition}) n ON n.log_id=r.log_id AND n.log_date=r.log_date";
        string rawFrom=" FROM log_events e";
        string match="r.payload_hash=e.payload_hash AND r.group_id=e.group_id AND r.event_version=e.event_version AND r.category=e.category AND r.result=e.result AND r.occurred_utc=e.occurred_utc AND r.log_date=DATE(e.occurred_utc) AND r.created_utc=e.ingested_utc AND r.account_id <=> e.account_id AND r.character_id <=> e.character_id AND r.channel_id=e.channel_id AND r.zone_id=e.zone_id AND n.created_utc=r.created_utc AND p.group_id=e.group_id AND p.account_id <=> e.account_id AND p.character_id <=> e.character_id AND p.channel_id=e.channel_id AND p.zone_id=e.zone_id AND "+
            string.Join(" AND ",NumericProjectionColumns.Details[legacy].Select(col=>$"n.{col} <=> "+(col=="transaction_id"?"UNHEX(REPLACE(p.transaction_id,'-',''))":"p."+col)));
        await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,true,ct);
        long expected=await CountAsync(db,tx,"SELECT COUNT(*)"+rawFrom+" WHERE "+rawWhere,c,opt.GroupId,ct);
        long legacyCount=await CountAsync(db,tx,$"SELECT COUNT(*) FROM {legacy} WHERE occurred_utc>=@from AND occurred_utc<@to",c,opt.GroupId,ct);
        long numericCount=await CountAsync(db,tx,$"SELECT COUNT(*) FROM {numeric} PARTITION ({c.Partition})",c,opt.GroupId,ct);
        long receiptCount=await CountAsync(db,tx,"SELECT COUNT(*) FROM log_event_receipts WHERE category=@category AND event_version=2 AND log_date>=@from AND log_date<@to",c,opt.GroupId,ct);
        long matched=await CountAsync(db,tx,"SELECT COUNT(*)"+rawFrom+receiptJoin+legacyJoin+numericJoin+" WHERE "+rawWhere+" AND "+match,c,opt.GroupId,ct);
        if(expected!=legacyCount||expected!=numericCount||expected!=receiptCount||expected!=matched)
            throw new InvalidDataException("Partition source reconciliation failed.");
        string dir=ArchiveSafety.NewDirectory(opt.Root,output);
        var files=new List<ArchiveSafety.DataFile>();
        foreach(var (name,sql) in new[]{
            ("canonical.jsonl.gz","SELECT e.*"+rawFrom+" WHERE "+rawWhere+" ORDER BY e.event_id"),
            ("receipt.jsonl.gz","SELECT r.*"+rawFrom+receiptJoin+" WHERE "+rawWhere+" ORDER BY r.log_id"),
            ("legacy.jsonl.gz","SELECT p.*"+rawFrom+legacyJoin+" WHERE "+rawWhere+" ORDER BY p.event_id,p.occurred_utc"),
            ("numeric.jsonl.gz",$"SELECT n.* FROM {numeric} PARTITION ({c.Partition}) n ORDER BY n.log_id,n.log_date")})
            files.Add(await ExportAsync(db,tx,sql,c,opt.GroupId,dir,name,expected,ct));
        await tx.CommitAsync(ct);
        await ArchiveSafety.WriteManifestAsync(dir,new(ArchiveSafety.Version,"DbPartition",opt.GroupId,opt.ExpectedDatabase!,DateTimeOffset.UtcNow,
            numeric,c.Partition,c.From,c.To,null,null,files.ToArray()),ct);
        Console.WriteLine($"Partition archive verified: {numeric} {c.Partition}, {expected} rows per dataset. Source retained.");
    }
}
