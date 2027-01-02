using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using Target=Game.Tool.EventLogBrowserService.Target;
using static Game.Tool.LogServerMonitorService;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

// Advisory diagnostics only. No replay, checkpoint edits, source deletion or DB writes.
internal static class EventLogCollectionDiagnostics
{
    internal const int SampleLimit=500, MaxReverse=500;
    internal const long MaxHashFile=16L*1024*1024, MaxHashTotal=64L*1024*1024;
    internal static readonly TimeSpan Delay=TimeSpan.FromMinutes(5), ClockTolerance=TimeSpan.FromMinutes(1);
    internal enum State { Pending, MissingCandidate, Progress, Stalled, MetadataComplete, Verified, Conflict, Unknown, SourceUnconfirmed }
    internal sealed record Checkpoint(string Relative,long Bytes,long Offset,long Count,bool Complete,DateTime UpdatedUtc,byte[] Hash);
    internal sealed record FileResult(string Relative,long Bytes,long? Offset,DateTime? ModifiedUtc,DateTime? UpdatedUtc,State State,string Note);
    internal sealed record EventResult(string Sample,string EventId,string LogId,string TransactionId,DateTime? OccurredUtc,DateTime RegisteredUtc,double? DelaySeconds,string Status);
    internal sealed record Report(Target Target,Health Health,DateTime DbUtc,string ScopeNote,FileResult[] Files,EventResult[] Events,bool Limited);
    private static readonly Regex Location=new(@"^Channel([0-9]{2,10})-Zone([0-9]{2,10})-Instance([0-9]{2,10})\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    internal static bool Canonical(int group,string relative)
    {
        var p=relative.Split('/');
        if(relative.Length>512||p.Length!=5||p[0]!=(group==0?"Global":FormattableString.Invariant($"Group{group:D2}"))||
           !(group==0?p[1]=="AccountServer":p[1] is "GatewayServer" or "ZoneServer")||
           !p[3].StartsWith("Run-",StringComparison.Ordinal)||!Guid.TryParseExact(p[3][4..],"N",out var run)||run==Guid.Empty||p[3]!=$"Run-{run:N}"||
           !EventLogFormat.TryGetPrefix(p[4],out _))return false;
        var m=Location.Match(p[2]);
        return m.Success&&int.TryParse(m.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int c)&&
            int.TryParse(m.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int z)&&
            int.TryParse(m.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int i)&&
            p[2]==FormattableString.Invariant($"Channel{c:D2}-Zone{z:D2}-Instance{i:D2}")&&
            (group==0?c==0&&z==0:c>0)&&(p[1]!="GatewayServer"||z==0)&&(p[1]!="ZoneServer"||z>0);
    }
    internal static State ClassifyFile(FileCandidate file,Checkpoint? cp,DateTime dbUtc,bool clockOk)
    {
        if(cp!=null&&(cp.Relative!=file.Relative||cp.Bytes!=file.Bytes||cp.Offset<0||cp.Offset>cp.Bytes||
            cp.Count<0||(cp.Offset==0)!=(cp.Count==0)||cp.Complete!=(cp.Offset==cp.Bytes)||cp.Hash.Length!=32))return State.Conflict;
        if(cp?.Complete==true)return State.MetadataComplete;
        if(!clockOk||file.ModifiedUtc==default||file.ModifiedUtc>dbUtc+ClockTolerance||
            (cp!=null&&cp.UpdatedUtc>dbUtc+ClockTolerance))return State.Unknown;
        bool old=dbUtc-file.ModifiedUtc>=Delay;
        return cp==null?(old?State.MissingCandidate:State.Pending):
            old&&dbUtc-cp.UpdatedUtc>=Delay?State.Stalled:State.Progress;
    }
    internal static string DelayStatus(DateTime? occurred,DateTime registered)
    {
        if(occurred==null)return "원본 이벤트 미확인";
        var elapsed=registered-occurred.Value;
        if(elapsed< -ClockTolerance)return "시계 불일치 후보";
        return elapsed>=Delay?"등록 지연":"정상 범위";
    }
    internal static async Task<State> VerifyHashAsync(string root,FileCandidate f,Checkpoint cp,CancellationToken ct)
    {
        if(f.Bytes>MaxHashFile)return State.MetadataComplete;
        try
        {
            string path=Path.Combine(Path.GetFullPath(root),f.Relative.Replace('/',Path.DirectorySeparatorChar));
            for(DirectoryInfo? dir=new FileInfo(path).Directory;dir!=null;dir=dir.Parent)
                if(!dir.Exists||dir.LinkTarget!=null||(dir.Attributes&FileAttributes.ReparsePoint)!=0)return State.Unknown;
            var info=new FileInfo(path);
            if(!info.Exists||info.LinkTarget!=null||(info.Attributes&FileAttributes.ReparsePoint)!=0||info.Length!=f.Bytes||info.LastWriteTimeUtc!=f.ModifiedUtc)return State.Unknown;
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
            if(stream.Length!=f.Bytes)return State.Unknown;
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[65536];long remaining=f.Bytes;
            while(remaining>0)
            {
                int n=await stream.ReadAsync(buffer.AsMemory(0,(int)Math.Min(remaining,buffer.Length)),ct).ConfigureAwait(false);
                if(n==0)return State.Unknown;
                digest.AppendData(buffer,0,n);remaining-=n;
            }
            if(await stream.ReadAsync(buffer.AsMemory(0,1),ct).ConfigureAwait(false)!=0)return State.Unknown;
            byte[] hash=digest.GetHashAndReset();
            info.Refresh();
            if(!info.Exists||info.LinkTarget!=null||(info.Attributes&FileAttributes.ReparsePoint)!=0||info.Length!=f.Bytes||info.LastWriteTimeUtc!=f.ModifiedUtc||stream.Length!=f.Bytes)return State.Unknown;
            return hash.SequenceEqual(cp.Hash)?State.Verified:State.Conflict;
        }
        catch(OperationCanceledException){throw;}
        catch(IOException){return State.Unknown;}
        catch(UnauthorizedAccessException){return State.Unknown;}
    }
    internal static async Task<Report> ReadAsync(Target target,string plan,string root,CancellationToken ct)
    {
#if GAMETOOL_MYSQL
        // The root must be the configured collector directory, not an arbitrary folder.
        if(!target.Enabled||!MatchPlan(new[]{target},plan,root).Contains(target.GroupId))
            throw new InvalidDataException("Plan, target or source root mismatch.");
        var health=ReadHealth(target,plan,DateTimeOffset.UtcNow);
        var scan=await Task.Run(()=>ScanFiles(target,root,ct),ct).ConfigureAwait(false);
        await using var db=await EventLogBrowserService.OpenReadOnlyAsync(target,ct).ConfigureAwait(false);
        await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,true,ct).ConfigureAwait(false);
        DateTime now;
        using(var cmd=new MySqlCommand("SELECT UTC_TIMESTAMP(6)",db,tx))
            now=DateTime.SpecifyKind((DateTime)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!,DateTimeKind.Utc);
        bool clockOk=(DateTime.UtcNow-now).Duration()<=ClockTolerance;
        bool numeric=await EventLogBrowserService.HasNumericProjectionAsync(db,tx,target,ct).ConfigureAwait(false);
        var files=new List<FileResult>();var cps=new Dictionary<string,Checkpoint>(StringComparer.Ordinal);
        var candidates=scan.Files.Where(f=>Canonical(target.GroupId,f.Relative)).ToArray();
        foreach(var chunk in candidates.Chunk(128))
        {
            ct.ThrowIfCancellationRequested();
            var names=chunk.Select((_,i)=>"@f"+i.ToString(CultureInfo.InvariantCulture)).ToArray();
            using var cmd=new MySqlCommand("SELECT file_id,relative_path,total_bytes,byte_offset,event_count,completed,updated_utc,content_hash FROM log_file_checkpoints WHERE file_id IN ("+string.Join(",",names)+")",db,tx);
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue(names[i],chunk[i].Id);
            using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
                cps.Add(Convert.ToHexString((byte[])reader.GetValue(0)),ReadCheckpoint(reader));
        }
        bool limited=scan.Limited||scan.Status!="관측된 로컬 파일 후보"||scan.Skipped>0||candidates.Length!=scan.Files.Length;
        // Independent reverse sample: only old incomplete checkpoints, never completed archived files.
        using(var cmd=new MySqlCommand("SELECT file_id,relative_path,total_bytes,byte_offset,event_count,completed,updated_utc,content_hash FROM log_file_checkpoints WHERE completed=0 AND updated_utc<=@cut ORDER BY updated_utc,file_id LIMIT @limit",db,tx))
        {
            cmd.Parameters.AddWithValue("@cut",now-Delay);cmd.Parameters.AddWithValue("@limit",MaxReverse+1);
            using var reader=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var observed=candidates.Select(f=>Convert.ToHexString(f.Id)).ToHashSet(StringComparer.Ordinal);
            int n=0;
            while(await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if(n++>=MaxReverse){limited=true;break;}
                var cp=ReadCheckpoint(reader);var id=(byte[])reader.GetValue(0);
                if(observed.Contains(Convert.ToHexString(id)))continue;
                bool valid=Canonical(target.GroupId,cp.Relative)&&SHA256.HashData(Encoding.UTF8.GetBytes(cp.Relative)).SequenceEqual(id);
                files.Add(new(cp.Relative,cp.Bytes,cp.Offset,null,cp.UpdatedUtc,valid?State.SourceUnconfirmed:State.Conflict,
                    valid?"관측 파일 표본에 없음 (원격/이동/검사 한도 가능)":"체크포인트 경로/ID 불일치"));
            }
        }
        var events=new List<EventResult>();
        // Recent registrations include old events that were ingested late; canonical sample detects missing receipts in the other direction.
        if(numeric)limited|=await ReadEvents(db,tx,target,now,true,true,events,ct).ConfigureAwait(false);
        limited|=await ReadEvents(db,tx,target,now,numeric,false,events,ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        // Release DB snapshot before hashing local files.
        long budget=MaxHashTotal;
        foreach(var f in candidates.OrderByDescending(x=>x.ModifiedUtc))
        {
            ct.ThrowIfCancellationRequested();
            cps.TryGetValue(Convert.ToHexString(f.Id),out var cp);
            State state=ClassifyFile(f,cp,now,clockOk);string note="";
            if(cp!=null&&(state is State.MetadataComplete or State.Progress or State.Stalled))
            {
                if(f.Bytes<=MaxHashFile&&f.Bytes<=budget)
                {
                    budget-=f.Bytes;
                    var verified=await VerifyHashAsync(root,f,cp,ct).ConfigureAwait(false);
                    if(verified==State.Verified){note="SHA-256 일치";if(cp.Complete)state=State.Verified;}
                    else {state=verified;note=verified==State.Conflict?"SHA-256 불일치":"파일 변경/읽기 미확인";}
                }
                else {note="해시 검증 한도 제외";limited=true;}
            }
            files.Add(new(f.Relative,f.Bytes,cp?.Offset,f.ModifiedUtc,cp?.UpdatedUtc,state,note));
        }
        return new(target,health,now,scan.Status+$" · 제외 {scan.Skipped+scan.Files.Length-candidates.Length} · "+(numeric?"숫자형 등록/발생 표본":"레거시 발생 표본")+
            (clockOk?"":" · 로컬/DB UTC 차이: 파일 지연 미판정"),files.ToArray(),events.ToArray(),limited);
#else
        await Task.CompletedTask;throw new NotSupportedException();
#endif
    }
#if GAMETOOL_MYSQL
    private static Checkpoint ReadCheckpoint(MySqlDataReader r)=>new(r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetBoolean(5),DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc),(byte[])r.GetValue(7));
    private const string Tx="COALESCE(e.currency_transaction_id,NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.Economy.TransactionId')),'null'),NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.EquipmentOwnership.TransactionId')),'null'),NULLIF(JSON_UNQUOTE(JSON_EXTRACT(e.payload,'$.Event.SaveReason.TransactionId')),'null'))";
    private const string Match="r.payload_hash=e.payload_hash AND r.group_id=e.group_id AND r.event_version=e.event_version AND r.category=e.category AND r.result=e.result AND r.occurred_utc=e.occurred_utc AND r.log_date=DATE(e.occurred_utc) AND r.created_utc=e.ingested_utc AND r.account_id <=> e.account_id AND r.character_id <=> e.character_id AND r.channel_id=e.channel_id AND r.zone_id=e.zone_id";
    private const string ReceiptId="LOWER(CONCAT_WS('-',SUBSTRING(HEX(r.event_id),1,8),SUBSTRING(HEX(r.event_id),9,4),SUBSTRING(HEX(r.event_id),13,4),SUBSTRING(HEX(r.event_id),17,4),SUBSTRING(HEX(r.event_id),21,12)))";
    private static async Task<bool> ReadEvents(MySqlConnection db,MySqlTransaction tx,Target target,DateTime now,bool numeric,bool byReceipt,List<EventResult> events,CancellationToken ct)
    {
        string sql=byReceipt
            ?"SELECT "+ReceiptId+",r.log_id,"+Tx+",r.occurred_utc,r.created_utc,CASE WHEN "+Match+" THEN 1 ELSE 0 END,e.event_id FROM log_event_receipts r LEFT JOIN log_events e ON e.event_id="+ReceiptId+" AND e.group_id=@group WHERE r.group_id=@group AND r.created_utc>=@from AND r.created_utc<=@now ORDER BY r.created_utc DESC,r.log_id DESC LIMIT @limit"
            :"SELECT e.event_id,"+(numeric?"r.log_id":"NULL")+","+Tx+",e.occurred_utc,e.ingested_utc,"+(numeric?"CASE WHEN "+Match+" THEN 1 ELSE 0 END":"1")+",e.event_id FROM log_events e"+(numeric?" LEFT JOIN log_event_receipts r ON r.event_id=UNHEX(REPLACE(e.event_id,'-','')) AND r.group_id=@group":"")+" WHERE e.group_id=@group AND e.occurred_utc>=@from AND e.occurred_utc<=@now ORDER BY e.occurred_utc DESC,e.event_id DESC LIMIT @limit";
        using var cmd=new MySqlCommand(sql,db,tx);
        cmd.Parameters.AddWithValue("@group",target.GroupId);cmd.Parameters.AddWithValue("@from",now.AddHours(-1));
        cmd.Parameters.AddWithValue("@now",now);cmd.Parameters.AddWithValue("@limit",SampleLimit+1);
        using var r=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int n=0;
        while(await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if(n++>=SampleLimit)return true;
            DateTime occurred=DateTime.SpecifyKind(r.GetDateTime(3),DateTimeKind.Utc),registered=DateTime.SpecifyKind(r.GetDateTime(4),DateTimeKind.Utc);
            string status=numeric&&r.GetInt32(5)!=1?(r.IsDBNull(6)?"원본 이벤트 미확인":r.IsDBNull(1)?"LogId 미확인":"Receipt 정합성 불일치"):DelayStatus(occurred,registered);
            events.Add(new(byReceipt?"등록":"발생",r.GetString(0),r.IsDBNull(1)?"":Convert.ToString(r.GetValue(1),CultureInfo.InvariantCulture)??"",r.IsDBNull(2)?"":r.GetString(2),occurred,registered,(registered-occurred).TotalSeconds,status));
        }
        return false;
    }
#endif
}
