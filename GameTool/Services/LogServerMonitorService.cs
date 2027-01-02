using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using Target=Game.Tool.EventLogBrowserService.Target;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

internal static class LogServerMonitorService
{
    internal const int MaxFiles=2000, MaxEntries=20000;
    internal sealed record Health(Target Target,CollectorHealthSnapshot? Snapshot,string Status,DateTimeOffset ObservedUtc);
    internal sealed record TableInfo(string Name,decimal? EstimatedRows,decimal Bytes);
    internal sealed record PartitionInfo(string Table,int Count,string LastBoundary,decimal? FutureRows,decimal Bytes);
    internal sealed record Checkpoints(decimal Files,decimal Incomplete,decimal InputLines,decimal RemainingBytes,DateTime? LastUtc);
    internal sealed record FileCandidate(string Relative,long Bytes,byte[] Id,DateTime ModifiedUtc=default);
    internal sealed record FileScan(FileCandidate[] Files,bool Limited,int Skipped,string Status);
    internal sealed record FileState(string Relative,long Bytes,long? Offset,string State);
    internal sealed record RetentionCandidate(string Table,string Partition,DateOnly EndExclusive,decimal? EstimatedRows);
    internal sealed record Details(Checkpoints Checkpoints,TableInfo[] Tables,PartitionInfo[] Partitions,string NumericState,
        FileState[] Files,FileScan? Scan,DateTimeOffset CapturedUtc,RetentionCandidate[]? Retention=null);
    private static readonly Regex Location=new(@"^Channel[0-9]{2,10}-Zone[0-9]{2,10}-Instance[0-9]{2,10}\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static string Scope(Target t)=>t.GroupId==0?"Global":"Group"+t.GroupId.ToString("D2",CultureInfo.InvariantCulture);
    private static bool Plain(FileSystemInfo info)=>info.LinkTarget==null&&(info.Attributes&FileAttributes.ReparsePoint)==0;
    private static void RequireDirectory(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if(!d.Exists||!Plain(d))throw new IOException("Directory unavailable or linked.");
    }
    // The selected plan must describe the same DB endpoint, not merely the same scope name.
    internal static HashSet<int> MatchPlan(Target[] targets,string plan,string? auditRoot=null)
    {
        var matched=new HashSet<int>();string root=Path.GetFullPath(plan);
        if(!Directory.Exists(root))return matched;
        RequireDirectory(root);
        var info=new FileInfo(Path.Combine(root,"LogServer.Plan.json"));
        if(!info.Exists||!Plain(info)||info.Length>1024*1024)return matched;
        using var stream=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>1024*1024)return matched;
        using var doc=JsonDocument.Parse(stream);
        var ids=new HashSet<int>();
        foreach(var e in doc.RootElement.EnumerateArray())
        {
            var c=e.GetProperty("collector");
            int group=c.GetProperty("GroupId").GetInt32();
            if(!ids.Add(group))throw new InvalidDataException("Duplicate plan scope.");
            var t=targets.FirstOrDefault(x=>x.GroupId==group);
            if(t==null||!t.Enabled||!e.GetProperty("enabled").GetBoolean())continue;
            string name=Scope(t);
            if((auditRoot==null||(Path.IsPathFullyQualified(c.GetProperty("Directory").GetString()!)&&
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(c.GetProperty("Directory").GetString()!)),Path.TrimEndingDirectorySeparator(Path.GetFullPath(auditRoot)),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)))&&
                e.GetProperty("scope").GetString()==name&&
                c.GetProperty("Scope").GetString()==(group==0?"Global":"Group")&&
                e.GetProperty("log_database").GetString()==t.Database&&c.GetProperty("ExpectedDatabase").GetString()==t.Database&&
                string.Equals(e.GetProperty("log_host").GetString(),t.Host,StringComparison.OrdinalIgnoreCase)&&
                e.GetProperty("log_port").GetUInt32()==t.Port&&
                string.Equals(Path.GetFullPath(c.GetProperty("StopFile").GetString()!),Path.Combine(root,"RunState",$"LogServer.{name}.stop"),StringComparison.OrdinalIgnoreCase))
                matched.Add(group);
        }
        return matched;
    }
    internal static Health ReadHealth(Target target,string plan,DateTimeOffset now)
    {
        if(!target.Enabled)return new(target,null,"비활성",now);
        try
        {
            string dir=Path.Combine(Path.GetFullPath(plan),"RunState");
            if(!Directory.Exists(dir))return new(target,null,"계획 상태 폴더 없음",now);
            RequireDirectory(dir);
            var info=new FileInfo(Path.Combine(dir,$"LogServer.{Scope(target)}.health.json"));
            if(!info.Exists)return new(target,null,"상태 미수신",now);
            if(!Plain(info)||info.Length>CollectorHealthContract.MaxSnapshotBytes)throw new IOException("Invalid health file.");
            using var stream=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            byte[] data=new byte[CollectorHealthContract.MaxSnapshotBytes+1];
            int length=0,n;
            while(length<data.Length&&(n=stream.Read(data,length,data.Length-length))>0)length+=n;
            if(length>=data.Length)throw new IOException("Health file too large.");
            var snapshot=JsonSerializer.Deserialize<CollectorHealthSnapshot>(data.AsSpan(0,length));
            if(!CollectorHealthContract.Valid(snapshot,target.GroupId,target.Database,now))return new(target,null,"상태 ID/시간 불일치",now);
            var s=snapshot!;
            string status=s.Phase switch
            {
                CollectorHealthPhase.Stopped=>"종료 기록",
                CollectorHealthPhase.Faulted=>"장애 종료 기록",
                _ when !CollectorHealthContract.Fresh(s,now)=>"상태 지연/미확인",
                CollectorHealthPhase.Starting=>"시작 중",
                CollectorHealthPhase.Scanning=>"파일 검사·수집 중",
                CollectorHealthPhase.Waiting=>"대기",
                CollectorHealthPhase.ScanErrors=>"수집 오류",
                _=>"미확인"
            };
            return new(target,s,status,now);
        }
        catch(Exception ex) {return new(target,null,"상태 읽기 실패: "+ex.GetType().Name,now);}
    }
    internal static FileScan ScanFiles(Target target,string auditRoot,CancellationToken ct)
    {
        var found=new List<FileCandidate>();int visited=0,skipped=0;bool limited=false;
        var watch=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string root=Path.GetFullPath(auditRoot);
            string scope=Path.Combine(root,Scope(target));
            RequireDirectory(root);
            if(!Directory.Exists(scope))return new(Array.Empty<FileCandidate>(),false,0,"범위 폴더 없음 — 미확인");
            RequireDirectory(scope);
            bool Budget()
            {
                ct.ThrowIfCancellationRequested();
                if(visited>=MaxEntries||found.Count>=MaxFiles||watch.Elapsed>TimeSpan.FromSeconds(5)){limited=true;return false;}
                visited++;return true;
            }
            IEnumerable<DirectoryInfo> Dirs(string dir)
            {
                foreach(var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if(!Budget())yield break;
                    if(entry is DirectoryInfo d&&Plain(d))yield return d;else skipped++;
                }
            }
            foreach(string role in target.GroupId==0?new[]{"AccountServer"}:new[]{"GatewayServer","ZoneServer"})
            {
                if(limited)break;
                string rolePath=Path.Combine(scope,role);
                if(!Directory.Exists(rolePath))continue;
                RequireDirectory(rolePath);
                foreach(var location in Dirs(rolePath))
                {
                    if(limited)break;
                    if(!Location.IsMatch(location.Name)){skipped++;continue;}
                    foreach(var run in Dirs(location.FullName))
                    {
                        if(limited)break;
                        if(!run.Name.StartsWith("Run-",StringComparison.Ordinal)||!Guid.TryParseExact(run.Name[4..],"N",out var id)||id==Guid.Empty){skipped++;continue;}
                        foreach(var entry in run.EnumerateFileSystemInfos())
                        {
                            if(!Budget())break;
                            if(entry is not FileInfo file||!Plain(file)||!file.Name.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)||
                                !EventLogFormat.TryGetPrefix(file.Name,out _)){skipped++;continue;}
                            string relative=Path.GetRelativePath(root,file.FullName).Replace('\\','/');
                            if(relative.Length>512||file.Length<=0){skipped++;continue;}
                            found.Add(new(relative,file.Length,SHA256.HashData(Encoding.UTF8.GetBytes(relative)),file.LastWriteTimeUtc));
                        }
                    }
                }
            }
            return new(found.ToArray(),limited,skipped,limited?"부분 표본 (한도/시간 도달)":"관측된 로컬 파일 후보");
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){return new(found.ToArray(),true,skipped,"부분/미확인: "+ex.GetType().Name);}
    }
    internal static string Classify(long size,string path,string? storedPath,long? expectedBytes,long? offset,bool? completed)
    {
        if(storedPath is null)return "체크포인트 없음";
        if(storedPath!=path||expectedBytes!=size||offset is null||offset<0||offset>size||completed is null||completed!=(offset==size))
            return "길이/상태 불일치";
        return completed.Value?"수집 완료 기록":"부분 수집 기록";
    }

    internal static async Task<Details> ReadDetailsAsync(Target target,string auditRoot,bool compareFiles,CancellationToken ct,LogRetentionPolicy? retentionPolicy=null)
    {
#if GAMETOOL_MYSQL
        // Filesystem metadata only; never read/log the JSONL or compute content hashes.
        FileScan? scan=compareFiles?await Task.Run(()=>ScanFiles(target,auditRoot,ct),ct).ConfigureAwait(false):null;
        await using var db=await EventLogBrowserService.OpenReadOnlyAsync(target,ct).ConfigureAwait(false);
        Checkpoints checkpoint;
        using(var command=new MySqlCommand("""
            SELECT COUNT(*),COALESCE(SUM(CASE WHEN completed=0 THEN 1 ELSE 0 END),0),
            COALESCE(SUM(event_count),0),COALESCE(SUM(total_bytes-byte_offset),0),MAX(updated_utc)
            FROM log_file_checkpoints
            """,db))
        using(var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if(!await reader.ReadAsync(ct).ConfigureAwait(false))throw new InvalidDataException("Checkpoint aggregate unavailable.");
            checkpoint=new(Dec(reader.GetValue(0)),Dec(reader.GetValue(1)),Dec(reader.GetValue(2)),Dec(reader.GetValue(3)),
                reader.IsDBNull(4)?null:DateTime.SpecifyKind(reader.GetDateTime(4),DateTimeKind.Utc));
        }
        string numeric;
        try{numeric=await EventLogBrowserService.HasNumericProjectionAsync(db,null,target,ct).ConfigureAwait(false)?"활성":"기존/마커 미노출";}
        catch(OperationCanceledException){throw;}
        catch(Exception ex){numeric="미확인: "+ex.GetType().Name;}
        var tables=new List<TableInfo>();
        using(var command=new MySqlCommand("""
            SELECT table_name,table_rows,COALESCE(data_length,0)+COALESCE(index_length,0)
            FROM information_schema.tables WHERE table_schema=DATABASE() AND table_type='BASE TABLE'
            ORDER BY table_name LIMIT 257
            """,db))
        using(var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if(tables.Count==256)throw new InvalidDataException("Table metadata limit.");
                tables.Add(new(reader.GetString(0),reader.IsDBNull(1)?null:Dec(reader.GetValue(1)),Dec(reader.GetValue(2))));
            }
        }
        var partitions=new List<PartitionInfo>();
        using(var command=new MySqlCommand("""
            SELECT table_name,COUNT(*),
            COALESCE(MAX(CASE WHEN partition_description<>'MAXVALUE' THEN partition_description END),''),
            SUM(CASE WHEN partition_name='p_future' THEN table_rows ELSE NULL END),
            COALESCE(SUM(COALESCE(data_length,0)+COALESCE(index_length,0)),0)
            FROM information_schema.partitions WHERE table_schema=DATABASE() AND partition_name IS NOT NULL
            GROUP BY table_name ORDER BY table_name LIMIT 257
            """,db))
        using(var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if(partitions.Count==256)throw new InvalidDataException("Partition metadata limit.");
                partitions.Add(new(reader.GetString(0),Convert.ToInt32(reader.GetValue(1),CultureInfo.InvariantCulture),reader.GetString(2),
                    reader.IsDBNull(3)?null:Dec(reader.GetValue(3)),Dec(reader.GetValue(4))));
            }
        }
        var retention=new List<RetentionCandidate>();
        if(retentionPolicy!=null&&target.GroupId>0&&numeric=="활성")
        {
            var rule=retentionPolicy.ForGroup(target.GroupId);
            var today=DateOnly.FromDateTime(DateTime.UtcNow);
            using var command=new MySqlCommand("""
                SELECT table_name,partition_name,partition_description,table_rows
                FROM information_schema.partitions
                WHERE table_schema=DATABASE() AND partition_method='RANGE COLUMNS'
                AND REPLACE(partition_expression,'`','')='log_date'
                AND table_name IN ('gold_logs_numeric','red_diamond_logs_numeric','blue_diamond_logs_numeric','equipment_logs_numeric',
                'equipment_enhance_logs_numeric','equipment_upgrade_logs_numeric','equipment_option_logs_numeric',
                'equipment_socket_logs_numeric','equipment_state_logs_numeric','item_logs_numeric')
                AND partition_name NOT IN ('p_before','p_future')
                ORDER BY table_name,partition_ordinal_position LIMIT 20001
                """,db);
            using var reader=await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            int count=0;
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if(++count>20000)throw new InvalidDataException("Retention metadata limit.");
                string name=reader.GetString(0),part=reader.GetString(1);
                bool daily=name=="gold_logs_numeric";
                if(part.Length!=(daily?9:7)||!part.StartsWith("p",StringComparison.Ordinal)||
                    !DateOnly.TryParseExact(part[1..]+(daily?"":"01"),"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start)||
                    !DateOnly.TryParseExact(reader.GetString(2).Trim((char)39),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)||
                    end!=(daily?start.AddDays(1):start.AddMonths(1)))continue;
                if(end<=(daily?rule.GoldCutoff(today):rule.OtherCutoff(today)))
                    retention.Add(new(name,part,end,reader.IsDBNull(3)?null:Dec(reader.GetValue(3))));
            }
        }
        var files=new List<FileState>();
        if(scan!=null)
        {
            foreach(var chunk in scan.Files.Chunk(128))
            {
                ct.ThrowIfCancellationRequested();
                using var cmd=new MySqlCommand("",db);
                var names=new List<string>();
                var expected=chunk.ToDictionary(x=>Convert.ToHexString(x.Id),StringComparer.Ordinal);
                var seen=new HashSet<string>(StringComparer.Ordinal);
                foreach(var candidate in chunk){string name="@f"+names.Count;names.Add(name);cmd.Parameters.AddWithValue(name,candidate.Id);}
                cmd.CommandText="SELECT file_id,relative_path,total_bytes,byte_offset,completed FROM log_file_checkpoints WHERE file_id IN ("+string.Join(",",names)+")";
                using var data=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while(await data.ReadAsync(ct).ConfigureAwait(false))
                {
                    string key=Convert.ToHexString((byte[])data.GetValue(0));
                    if(!expected.TryGetValue(key,out var candidate)||!seen.Add(key))throw new InvalidDataException("Checkpoint identity conflict.");
                    long offset=data.GetInt64(3);
                    files.Add(new(candidate.Relative,candidate.Bytes,offset,Classify(candidate.Bytes,candidate.Relative,data.GetString(1),data.GetInt64(2),offset,data.GetBoolean(4))));
                }
                foreach(var candidate in chunk.Where(c=>!seen.Contains(Convert.ToHexString(c.Id))))
                    files.Add(new(candidate.Relative,candidate.Bytes,null,Classify(candidate.Bytes,candidate.Relative,null,null,null,null)));
            }
        }
        return new(checkpoint,tables.ToArray(),partitions.ToArray(),numeric,files.OrderBy(x=>x.State=="수집 완료 기록").ThenBy(x=>x.Relative,StringComparer.Ordinal).ToArray(),scan,DateTimeOffset.UtcNow,retention.ToArray());
#else
        await Task.CompletedTask;
        throw new NotSupportedException("MySqlConnector 미포함 빌드");
#endif
    }
    private static decimal Dec(object value)=>Convert.ToDecimal(value,CultureInfo.InvariantCulture);
}
