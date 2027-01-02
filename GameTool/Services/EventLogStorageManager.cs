using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using static Core.EventLog.LogArchiveSearch;
#if GAMETOOL_MYSQL
using MySqlConnector;
#endif

namespace Game.Tool;

// EL14 operational inventory. Never deletes or moves authoritative logs or database records.
internal static class EventLogStorageManager
{
    internal const int MaxFiles=20000,MaxDirectories=5000,MaxCleanup=100,IndexBytes=458880;
    internal sealed record Location(string Kind,string Root);
    internal sealed record Usage(string Location,string Group,string Category,long Files,long Bytes,string Note);
    internal sealed record ArchiveInfo(string Root,Entry Entry,string State);
    internal sealed record Volume(string Root,long Total,long Available,string Warning);
    internal sealed record Inventory(Usage[] Usage,ArchiveInfo[] Archives,Volume[] Volumes,bool Limited,int Skipped,string[] Errors);
    internal sealed record PolicySnapshot(string Path,string Text,string Hash);
    internal sealed record PolicyRow(string Group,int GoldDays,int OtherMonths,int FileDays,string GoldBefore,string OtherBefore,string FileBefore,string Status);
    internal sealed record CacheCandidate(string Path,long Bytes,DateTime ModifiedUtc,string Hash);
    internal sealed record CleanupPreview(string Scope,CacheCandidate[] Candidates,bool Limited,int Skipped,int Days);
    internal sealed record CleanupResult(int Removed,long Bytes,string[] Errors,bool Cancelled=false);
    private static readonly Regex CacheName=new(@"\A[0-9A-F]{64}\.idx\z",RegexOptions.CultureInvariant);
    private static readonly Regex GroupName=new(@"\AGroup([0-9]{2,10})\z",RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions Pretty=new(){WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};
    private static bool SafeError(Exception e)=>e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException or NotSupportedException or OverflowException;
    private static string Scope(int group)=>group==0?"Global":FormattableString.Invariant($"Group{group:D2}");
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static bool Inside(string root,string path)
    {
        var rel=Path.GetRelativePath(root,path);
        return !Path.IsPathRooted(rel)&&rel!=".."&&!rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
    private static void PlainDirectory(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if(!d.Exists||d.LinkTarget!=null||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("경로 없음 또는 연결 경로");
    }
    private static FileInfo PlainFile(string path)
    {
        var info=new FileInfo(path);
        if(!info.Exists||info.LinkTarget!=null||(info.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("파일 없음 또는 연결 경로");
        PlainDirectory(info.DirectoryName!);return info;
    }
    private static bool Linked(FileSystemInfo info)=>info.LinkTarget!=null||(info.Attributes&FileAttributes.ReparsePoint)!=0;
    internal static string Warning(long total,long available)=>total<=0?"확인 불가":
        available<10L*1024*1024*1024||available/(double)total<0.10?"주의: 여유 10GiB 또는 10% 미만":"정상";
    private static string Group(string name,HashSet<int> groups)
    {
        if(name=="Global"&&groups.Contains(0))return name;
        var m=GroupName.Match(name);
        return m.Success&&int.TryParse(m.Groups[1].Value,out int group)&&groups.Contains(group)&&name==Scope(group)?name:"미분류";
    }
    private static string Category(string file)=>EventLogFormat.TryGetPrefix(file,out var prefix)?prefix:"미분류";
    internal static async Task<Inventory> ScanAsync(IEnumerable<Location> locations,EventLogBrowserService.Target[] targets,CancellationToken ct)
    {
        var roots=locations.Where(x=>!string.IsNullOrWhiteSpace(x.Root)).Select(x=>new Location(x.Kind,Path.GetFullPath(x.Root))).ToArray();
        for(int i=0;i<roots.Length;i++)for(int j=i+1;j<roots.Length;j++)
            if(Inside(roots[i].Root,roots[j].Root)||Inside(roots[j].Root,roots[i].Root))throw new ArgumentException("저장소 경로가 겹칩니다.");
        var groupIds=targets.Select(t=>t.GroupId).ToHashSet();var errors=new List<string>();var archives=new List<ArchiveInfo>();
        var totals=new Dictionary<(string,string,string,string),(long Files,long Bytes)>();
        var volumes=new Dictionary<string,Volume>(StringComparer.OrdinalIgnoreCase);
        int files=0,dirs=0,skipped=0;bool limited=false;
        foreach(var location in roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                PlainDirectory(location.Root);
                var drive=new DriveInfo(Path.GetPathRoot(location.Root)!);
                if(drive.IsReady&&!volumes.ContainsKey(drive.Name))volumes.Add(drive.Name,new(drive.Name,drive.TotalSize,drive.AvailableFreeSpace,Warning(drive.TotalSize,drive.AvailableFreeSpace)));
            }
            catch(Exception e) when(SafeError(e)){errors.Add(location.Kind+": 경로/볼륨 확인 실패 ("+e.GetType().Name+")");}
            var pending=new Stack<(string Path,int Depth,string Group,string Category,string Note)>();
            pending.Push((location.Root,0,"미분류","미분류","파일 실제 길이"));
            while(pending.Count>0)
            {
                ct.ThrowIfCancellationRequested();
                if(dirs>=MaxDirectories||files>=MaxFiles){limited=true;break;}
                var d=pending.Pop();dirs++;
                try
                {
                    PlainDirectory(d.Path);
                    string group=d.Group,category=d.Category,note=d.Note;
                    if(location.Kind=="아카이브"&&File.Exists(Path.Combine(d.Path,"archive.json")))
                    {
                        try
                        {
                            var m=await ReadManifestAsync(d.Path,ct).ConfigureAwait(false);
                            bool known=targets.Any(t=>t.GroupId==m.GroupId&&t.Database==m.Database);
                            bool sizes=m.Files.All(f=>{try{return PlainFile(Path.Combine(d.Path,f.Name)).Length==f.CompressedBytes;}catch(Exception e) when(SafeError(e)){return false;}});
                            string state=!known?"미등록 그룹/DB":sizes?"길이 확인 · 해시 미검증":"파일 누락/길이 불일치";
                            group=known?Scope(m.GroupId):"미분류";category=m.Kind=="DbPartition"?m.Table!:Category(Path.GetFileName(m.RelativePath!));note=state;
                            if(archives.Count<1000)archives.Add(new(location.Root,new(d.Path,m,state),state));else limited=true;
                        }
                        catch(Exception e) when(SafeError(e)){note="매니페스트 오류";skipped++;}
                    }
                    foreach(var f in new DirectoryInfo(d.Path).EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        if(files>=MaxFiles){limited=true;break;}files++;
                        if(Linked(f)){skipped++;continue;}
                        string g=group,c=category,n=note;
                        if(location.Kind is "원본 JSONL" or "격리 JSONL" or "인덱스 캐시")
                        {
                            var rel=Path.GetRelativePath(location.Root,f.FullName).Split(Path.DirectorySeparatorChar);
                            g=rel.Length>1?Group(rel[0],groupIds):"미분류";
                            if(location.Kind=="인덱스 캐시")
                                c=rel.Length==3&&targets.Any(t=>Scope(t.GroupId)==g&&t.Database==rel[1])&&CacheName.IsMatch(f.Name)?"검색 인덱스":"미분류";
                            else c=rel.Length==5?Category(f.Name):"미분류";
                        }
                        long length=f.Length;var key=(location.Kind,g,c,n);totals.TryGetValue(key,out var value);
                        totals[key]=(checked(value.Files+1),checked(value.Bytes+length));
                    }
                    if(d.Depth>=12){if(Directory.EnumerateDirectories(d.Path).Any())limited=true;continue;}
                    foreach(var child in new DirectoryInfo(d.Path).EnumerateDirectories())
                    {
                        ct.ThrowIfCancellationRequested();
                        if(Linked(child)){skipped++;continue;}
                        if(dirs+pending.Count>=MaxDirectories){limited=true;break;}
                        pending.Push((child.FullName,d.Depth+1,group,category,note));
                    }
                }
                catch(Exception e) when(SafeError(e)){skipped++;}
            }
        }
        return new(totals.Select(x=>new Usage(x.Key.Item1,x.Key.Item2,x.Key.Item3,x.Value.Files,x.Value.Bytes,x.Key.Item4))
            .OrderBy(x=>x.Location).ThenBy(x=>x.Group).ThenBy(x=>x.Category).ToArray(),archives.ToArray(),volumes.Values.ToArray(),limited,skipped,errors.ToArray());
    }
    internal static async Task<Usage[]> ReadDbUsageAsync(EventLogBrowserService.Target target,CancellationToken ct)
    {
#if GAMETOOL_MYSQL
        await using var db=await EventLogBrowserService.OpenReadOnlyAsync(target,ct).ConfigureAwait(false);
        using var cmd=new MySqlCommand("SELECT TABLE_NAME,COALESCE(DATA_LENGTH,0),COALESCE(INDEX_LENGTH,0),COALESCE(TABLE_ROWS,0) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE' ORDER BY TABLE_NAME LIMIT 1001",db);
        using var r=await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);var rows=new List<Usage>();
        while(await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if(rows.Count>=1000)throw new InvalidDataException("DB 테이블 상한");
            long bytes=checked(Convert.ToInt64(r.GetValue(1),CultureInfo.InvariantCulture)+Convert.ToInt64(r.GetValue(2),CultureInfo.InvariantCulture));
            rows.Add(new("LogDB",Scope(target.GroupId),r.GetString(0),Convert.ToInt64(r.GetValue(3),CultureInfo.InvariantCulture),bytes,"데이터+인덱스 / 행 수 추정"));
        }
        return rows.ToArray();
#else
        await Task.CompletedTask;ct.ThrowIfCancellationRequested();throw new NotSupportedException("MySqlConnector 미포함");
#endif
    }
    private static byte[] ReadBounded(string path,int max)
    {
        PlainFile(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>max)throw new InvalidDataException("파일 크기 상한");
        byte[] bytes=new byte[(int)stream.Length];stream.ReadExactly(bytes);if(stream.ReadByte()!=-1)throw new IOException("파일 변경");return bytes;
    }
    internal static PolicySnapshot ReadPolicy(string configDirectory)
    {
        string path=Path.Combine(Path.GetFullPath(configDirectory),"LogRetention.json");
        byte[] bytes=ReadBounded(path,256*1024);_=LogRetentionPolicy.Parse(bytes);
        string text=Utf8.GetString(bytes).TrimStart('\uFEFF');return new(path,text,Digest(bytes));
    }
    internal static (LogRetentionPolicy Policy,string Json,PolicyRow[] Rows) PreviewPolicy(string text,EventLogBrowserService.Target[] targets,DateOnly today)
    {
        if(text.Length>256*1024)throw new InvalidDataException("정책 크기 상한");
        var policy=LogRetentionPolicy.Parse(Utf8.GetBytes(text));var rows=new List<PolicyRow>();
        foreach(int id in targets.Select(t=>t.GroupId).Concat(policy.Groups.Keys.Select(x=>int.Parse(x,CultureInfo.InvariantCulture))).Distinct().OrderBy(x=>x))
        {
            var rule=policy.ForGroup(id);bool known=targets.Any(t=>t.GroupId==id);
            rows.Add(new(Scope(id),rule.GoldDays,rule.OtherMonths,rule.AuditFileDays,rule.GoldCutoff(today).ToString("yyyy-MM-dd"),rule.OtherCutoff(today).ToString("yyyy-MM-dd"),
                rule.FileCutoff(today).ToString("yyyy-MM-dd"),(!known?"미등록 그룹 · 설정 유지":id==0?"Global DB 보관 미지원":"그룹 규칙")+(policy.Enabled?" / 활성":" / 계획만")));
        }
        return (policy,JsonSerializer.Serialize(policy,Pretty)+Environment.NewLine,rows.ToArray());
    }
    internal static string SavePolicy(PolicySnapshot snapshot,string text,EventLogBrowserService.Target[] targets,CancellationToken ct)
    {
        var preview=PreviewPolicy(text,targets,DateOnly.FromDateTime(DateTime.UtcNow));
        string path=Path.GetFullPath(snapshot.Path);
        if(Path.GetFileName(path)!="LogRetention.json")throw new IOException("정책 파일명 불일치");
        if(Digest(ReadBounded(path,256*1024))!=snapshot.Hash)throw new IOException("정책이 변경됨: 다시 불러오세요");
        string folder=Path.GetDirectoryName(path)!;
        string backup=Path.Combine(folder,"LogRetention."+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")+".bak");
        string? temp=null;byte[] bytes=Utf8.GetBytes(preview.Json);_=LogRetentionPolicy.Parse(bytes);
        try
        {
            string candidate=Path.Combine(folder,"LogRetention."+Guid.NewGuid().ToString("N")+".tmp");
            using(var stream=new FileStream(candidate,FileMode.CreateNew,FileAccess.Write,FileShare.None)){temp=candidate;stream.Write(bytes);stream.Flush(true);}
            ct.ThrowIfCancellationRequested();
            if(Digest(ReadBounded(path,256*1024))!=snapshot.Hash)throw new IOException("정책 변경 감지");
            PlainDirectory(folder);PlainFile(path);File.Replace(temp,path,backup);temp=null;
            if(Digest(ReadBounded(backup,256*1024))!=snapshot.Hash||Digest(ReadBounded(path,256*1024))!=Digest(bytes))
                throw new IOException("저장 후 검증 불일치: 백업 확인");
            return backup;
        }
        finally{if(temp!=null)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    private static string CacheScope(string root,EventLogBrowserService.Target target)
    {
        if(target.GroupId<0||!Regex.IsMatch(target.Database,@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z"))throw new ArgumentException("캐시 그룹");
        string folder=Path.Combine(Path.GetFullPath(root),Scope(target.GroupId),target.Database);
        if(!Inside(Path.GetFullPath(root),folder))throw new IOException("캐시 범위");return folder;
    }
    private static CacheCandidate InspectCache(string path,int days,DateTime now)
    {
        var file=PlainFile(path);
        if(!CacheName.IsMatch(file.Name)||file.Length!=IndexBytes||file.LastWriteTimeUtc>now.AddDays(-days))throw new InvalidDataException("관리 캐시/기한 불일치");
        DateTime modified=file.LastWriteTimeUtc;
        byte[] bytes=ReadBounded(path,IndexBytes);
        if(bytes.Length!=IndexBytes||!bytes.AsSpan(0,4).SequenceEqual("ELIX"u8)||System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4,4))!=1||
            Convert.ToHexString(bytes.AsSpan(40,32))!=Path.GetFileNameWithoutExtension(path))throw new InvalidDataException("인덱스 식별 불일치");
        file.Refresh();if(file.Length!=IndexBytes||file.LastWriteTimeUtc!=modified)throw new IOException("캐시 변경");
        return new(path,IndexBytes,modified,Digest(bytes));
    }
    internal static CleanupPreview PreviewCleanup(string indexRoot,EventLogBrowserService.Target target,int days,CancellationToken ct)
    {
        if(days is <1 or >3650)throw new ArgumentException("보존일 범위");
        string folder=CacheScope(indexRoot,target);var list=new List<CacheCandidate>();int skipped=0,inspected=0;bool limited=false;
        if(!Directory.Exists(folder))return new(folder,[],false,0,days);
        PlainDirectory(folder);var now=DateTime.UtcNow;
        foreach(string path in Directory.EnumerateFiles(folder,"*.idx",SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if(++inspected>1000||list.Count>=MaxCleanup){limited=true;break;}
            try{list.Add(InspectCache(path,days,now));}catch(Exception e) when(SafeError(e)){skipped++;}
        }
        return new(folder,list.OrderBy(c=>c.ModifiedUtc).ToArray(),limited,skipped,days);
    }
    internal static CleanupResult ApplyCleanup(string indexRoot,EventLogBrowserService.Target target,CleanupPreview preview,
        IReadOnlyList<CacheCandidate> selected,CancellationToken ct)
    {
        string folder=CacheScope(indexRoot,target);
        if(folder!=preview.Scope||preview.Days is <1 or >3650||selected.Count is <1 or >MaxCleanup||
            selected.DistinctBy(c=>c.Path,StringComparer.OrdinalIgnoreCase).Count()!=selected.Count||selected.Any(c=>!preview.Candidates.Contains(c)))
            throw new ArgumentException("미리보기 범위 불일치");
        PlainDirectory(folder);
        if(new DriveInfo(Path.GetPathRoot(folder)!).DriveType!=DriveType.Fixed)throw new IOException("로컬 고정 디스크만 정리");
        int removed=0;long bytes=0;var errors=new List<string>();
        foreach(var c in selected)
        {
            if(ct.IsCancellationRequested)return new(removed,bytes,errors.ToArray(),true);string? staged=null;
            try
            {
                if(Path.GetDirectoryName(Path.GetFullPath(c.Path))!=folder||InspectCache(c.Path,preview.Days,DateTime.UtcNow)!=c)
                    throw new IOException("캐시 변경 또는 범위 불일치");
                using(var exclusive=new FileStream(c.Path,FileMode.Open,FileAccess.Read,FileShare.None))
                    if(Convert.ToHexString(SHA256.HashData(exclusive))!=c.Hash)throw new IOException("캐시 변경");
                if(ct.IsCancellationRequested)return new(removed,bytes,errors.ToArray(),true);PlainDirectory(folder);PlainFile(c.Path);
                string move=Path.Combine(folder,Guid.NewGuid().ToString("N")+".cleanup");
                File.Move(c.Path,move,false);staged=move;
                if(Digest(ReadBounded(move,IndexBytes))!=c.Hash)throw new IOException("이동 후 캐시 변경");
                File.Delete(move);staged=null;removed++;bytes+=c.Bytes;
            }
            catch(Exception e) when(SafeError(e))
            {
                if(staged!=null)try{if(!File.Exists(c.Path)){PlainDirectory(folder);File.Move(staged,c.Path,false);staged=null;}}catch(Exception restore) when(SafeError(restore)){}
                errors.Add(Path.GetFileName(c.Path)+": "+e.GetType().Name+(staged!=null?" / 보존된 임시 파일 "+Path.GetFileName(staged):""));
            }
        }
        return new(removed,bytes,errors.ToArray());
    }
}
