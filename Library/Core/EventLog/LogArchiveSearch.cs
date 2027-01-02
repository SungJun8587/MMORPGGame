using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Core.EventLog;

// Read-only consumer of the EL14 v1 archive wire format. No database or file mutation.
public static class LogArchiveSearch
{
    public const int MaxResults=500, MaxArchives=32;
    private const int MaxLine=16*1024*1024, MaxPreview=16384;
    public sealed record Column(string Name,string Type);
    public sealed record DataFile(string Name,long Rows,long PlainBytes,string PlainHash,long CompressedBytes,string CompressedHash,Column[] Columns);
    public sealed record Manifest(int Version,string Kind,int GroupId,string Database,DateTimeOffset CreatedUtc,
        string? Table,string? Partition,DateOnly? From,DateOnly? To,string? RelativePath,string? FileId,DataFile[] Files);
    public sealed record Entry(string Directory,Manifest? Manifest,string Status);
    public sealed record Catalog(Entry[] Entries,bool Limited,int Skipped);
    public sealed record Filter(int GroupId,string Database,DateTime FromUtc,DateTime ToUtc,EventCategory? Category,
        long? Account,long? Character,int? Channel,Guid? EventId,Guid? Transaction,Guid? Correlation,string Keyword);
    public sealed record Row(Guid EventId,DateTime Utc,EventCategory Category,EventKind Kind,EventResult Result,long? Account,
        long? Character,int Channel,Guid? Transaction,Guid? Correlation,string Hash,string Preview,string Source,
        ulong? LogId=null,DateTime? CreatedUtc=null,bool Conflict=false);
    public sealed record IndexStats(int Reused,int Pruned,int Built,int Rejected,int WriteFailed);
    public sealed record Result(Row[] Rows,int Verified,int Failed,bool Limited,string[] Errors,IndexStats? Index=null);
    public static string? DefaultIndexRoot()=>LogArchiveIndex.DefaultRoot();
    internal static Guid? EventTransaction(ServiceEvent x)=>x.Currency?.TransactionId??x.Economy?.TransactionId??x.EquipmentOwnership?.TransactionId??x.SaveReason?.TransactionId;
    // Canonical fields read from the scoped LogDB (not credentials or connection details).
    public sealed record StoredEvent(Guid EventId,int Version,DateTime OccurredUtc,string Category,string Kind,string Result,
        string Role,int GroupId,int ChannelId,int ZoneId,int InstanceId,Guid RunId,long? Account,long? Character,
        Guid? Correlation,string Payload,byte[] PayloadHash,DateTime CreatedUtc,ulong? LogId);
    public static void ValidateFilter(Filter f)
    {
        if(f.GroupId<0||string.IsNullOrWhiteSpace(f.Database)||f.FromUtc.Kind!=DateTimeKind.Utc||f.ToUtc.Kind!=DateTimeKind.Utc||
           f.FromUtc.Year<1001||f.ToUtc.Year>9998||f.ToUtc<=f.FromUtc||f.ToUtc-f.FromUtc>TimeSpan.FromDays(366)||
           f.Account is <=0||f.Character is <=0||f.Channel is <=0||f.EventId==Guid.Empty||f.Transaction==Guid.Empty||
           f.Correlation==Guid.Empty||f.Keyword is null||f.Keyword.Length>100||
           (f.Category.HasValue&&!Enum.IsDefined(f.Category.Value)))
            throw new ArgumentException("Invalid search scope or limit.");
    }
    public static Row? MatchStoredEvent(StoredEvent stored,Filter f)
    {
        if(stored.Payload.Length>2*1024*1024||stored.PayloadHash.Length!=32||stored.OccurredUtc.Kind!=DateTimeKind.Utc||
           stored.CreatedUtc.Kind!=DateTimeKind.Utc||stored.LogId==0)
            throw Bad("Invalid stored event.");
        var e=Parse(Encoding.UTF8.GetBytes(stored.Payload),true);var x=e.Event;var source=e.Source;
        if(stored.GroupId!=f.GroupId||source.GroupId!=f.GroupId||source.ChannelId!=stored.ChannelId||
           source.ZoneId!=stored.ZoneId||source.InstanceId!=stored.InstanceId||source.InstanceId<0||source.RunId==Guid.Empty||source.RunId!=stored.RunId||source.ServerRole!=stored.Role||
           x.EventId!=stored.EventId||e.EventVersion!=stored.Version||x.Category.ToString()!=stored.Category||
           x.Kind.ToString()!=stored.Kind||x.Result.ToString()!=stored.Result||x.AccountId!=stored.Account||
           x.CharacterId!=stored.Character||x.CorrelationId!=stored.Correlation||
           Math.Abs((x.TimestampUtc.UtcDateTime-stored.OccurredUtc).Ticks)>9||
           (f.GroupId==0&&(source.Role!=EventServerRole.AccountServer||source.ChannelId!=0||source.ZoneId!=0||
               x.Category is not (EventCategory.Account or EventCategory.Auth)))||
           (f.GroupId>0&&(source.Role is not (EventServerRole.GatewayServer or EventServerRole.ZoneServer)||source.ChannelId<=0||
               (source.Role==EventServerRole.GatewayServer?source.ZoneId!=0:source.ZoneId<=0)))||
           (source.Role==EventServerRole.ZoneServer&&x.Economy==null&&
               x.Category is not (EventCategory.Session or EventCategory.Currency or EventCategory.GameplayAction or EventCategory.EquipOwnership or EventCategory.SaveEvidence))||
           !CryptographicOperations.FixedTimeEquals(stored.PayloadHash,SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(e,EventLogFormat.Json))))
            throw Bad("Stored event scope or hash mismatch.");
        var row=Create(e,Hex(stored.PayloadHash),"현재 LogDB",f,out bool match) with {LogId=stored.LogId,CreatedUtc=stored.CreatedUtc};
        return match?row:null;
    }
    private static readonly Dictionary<string,EventCategory> Tables=new(StringComparer.Ordinal)
    {
        ["gold_logs_numeric"]=EventCategory.Gold,["red_diamond_logs_numeric"]=EventCategory.RedDiamond,
        ["blue_diamond_logs_numeric"]=EventCategory.BlueDiamond,["equipment_logs_numeric"]=EventCategory.Equipment,
        ["equipment_enhance_logs_numeric"]=EventCategory.EquipmentEnhance,["equipment_upgrade_logs_numeric"]=EventCategory.EquipmentUpgrade,
        ["equipment_option_logs_numeric"]=EventCategory.EquipmentOption,["equipment_socket_logs_numeric"]=EventCategory.EquipmentSocket,
        ["equipment_state_logs_numeric"]=EventCategory.EquipmentState,["item_logs_numeric"]=EventCategory.Item
    };
    private static readonly JsonSerializerOptions PreviewJson=new(EventLogFormat.Json){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,WriteIndented=true};
    private static readonly JsonSerializerOptions Strict=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private static InvalidDataException Bad(string message)=>new(message);
    private static bool Hash(string? h)=>h is {Length:64} && h.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static string Hex(byte[] b)=>Convert.ToHexString(b);
    private static bool Linked(FileSystemInfo f)=>f.LinkTarget!=null||(f.Attributes&FileAttributes.ReparsePoint)!=0;
    private static void PlainDirectory(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if(!d.Exists||Linked(d))throw Bad("Archive directory missing or linked.");
    }
    private static FileStream Open(string directory,string name)
    {
        if(Path.GetFileName(name)!=name||name.Contains('\\')||name.Contains(':'))throw Bad("Invalid archive file name.");
        PlainDirectory(directory);var f=new FileInfo(Path.Combine(directory,name));
        if(!f.Exists||Linked(f))throw Bad("Archive file missing or linked.");
        return new FileStream(f.FullName,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan|FileOptions.Asynchronous);
    }
    private static void Unique(JsonElement n)
    {
        if(n.ValueKind==JsonValueKind.Object)
        {
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in n.EnumerateObject()){if(!seen.Add(p.Name))throw Bad("Duplicate JSON key.");Unique(p.Value);}
        }
        else if(n.ValueKind==JsonValueKind.Array)foreach(var v in n.EnumerateArray())Unique(v);
    }
    private static (EventSource Source,string Prefix) AuditIdentity(Manifest m)
    {
        var p=(m.RelativePath??"").Split('/');
        string scope=m.GroupId==0?"Global":FormattableString.Invariant($"Group{m.GroupId:D2}");
        if(p.Length!=5||m.RelativePath!.Length>512||p[0]!=scope||
           !(m.GroupId==0?p[1]=="AccountServer":p[1] is "GatewayServer" or "ZoneServer")||
           !p[3].StartsWith("Run-",StringComparison.Ordinal)||!Guid.TryParseExact(p[3][4..],"N",out var run)||run==Guid.Empty||
           p[3]!=$"Run-{run:N}"||!EventLogFormat.TryGetPrefix(p[4],out string prefix)||
           m.FileId!=Hex(SHA256.HashData(Encoding.UTF8.GetBytes(m.RelativePath))))throw Bad("Invalid audit identity.");
        var match=Regex.Match(p[2],@"\AChannel([0-9]{2,10})-Zone([0-9]{2,10})-Instance([0-9]{2,10})\z",RegexOptions.CultureInvariant);
        if(!match.Success||!int.TryParse(match.Groups[1].Value,out int c)||!int.TryParse(match.Groups[2].Value,out int z)||!int.TryParse(match.Groups[3].Value,out int i)||
           p[2]!=FormattableString.Invariant($"Channel{c:D2}-Zone{z:D2}-Instance{i:D2}")||
           (m.GroupId==0?(c!=0||z!=0):c<=0)||(p[1]=="GatewayServer"&&z!=0)||(p[1]=="ZoneServer"&&z<=0))
            throw Bad("Invalid audit coordinates.");
        return (new EventSource(p[1],m.GroupId,c,z,i,run),prefix);
    }
    public static async Task<Manifest> ReadManifestAsync(string directory,CancellationToken ct)
    {
        await using var stream=Open(directory,"archive.json");
        if(stream.Length is <=0 or >1048576)throw Bad("Manifest size.");
        byte[] bytes=new byte[(int)stream.Length];await stream.ReadExactlyAsync(bytes,ct);
        if(stream.ReadByte()!=-1)throw Bad("Manifest changed.");
        using var doc=JsonDocument.Parse(bytes);Unique(doc.RootElement);
        var m=doc.RootElement.Deserialize<Manifest>(Strict)??throw Bad("Missing manifest.");
        if(m.Version!=1||m.GroupId<0||!Regex.IsMatch(m.Database??"",@"\A[A-Za-z][A-Za-z0-9_]{0,63}\z")||
           m.CreatedUtc==default||m.CreatedUtc.Offset!=TimeSpan.Zero||m.Files is null||m.Files.Length is <1 or >4||
           m.Files.Any(f=>f is null||f.Rows<0||f.PlainBytes<0||f.Rows>f.PlainBytes||f.CompressedBytes<=0||
             !Hash(f.PlainHash)||!Hash(f.CompressedHash)||f.Columns is null||f.Columns.Length>256||
             f.Columns.Any(c=>c is null||string.IsNullOrWhiteSpace(c.Name)||string.IsNullOrWhiteSpace(c.Type))||
             f.Columns.Select(c=>c.Name).Distinct(StringComparer.Ordinal).Count()!=f.Columns.Length))
            throw Bad("Invalid manifest.");
        if(m.Kind=="AuditFile")
        {
            if(m.Files.Length!=1||m.Files[0].Name!="audit.jsonl.gz"||m.Files[0].Rows<1||m.Files[0].Columns.Length!=0||
               m.Table!=null||m.Partition!=null||m.From!=null||m.To!=null)throw Bad("Invalid audit manifest.");
            _=AuditIdentity(m);
        }
        else if(m.Kind=="DbPartition")
        {
            if(m.GroupId<=0||m.Table is null||!Tables.TryGetValue(m.Table,out var category)||m.From is not DateOnly from||m.To is not DateOnly to||
               from.Year<1001||to.Year>9998||m.RelativePath!=null||m.FileId!=null||
               m.Files.Length!=4||!m.Files.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal).SetEquals(
                   new[]{"canonical.jsonl.gz","receipt.jsonl.gz","legacy.jsonl.gz","numeric.jsonl.gz"})||
               m.Files.Any(f=>f.Columns.Length==0)||m.Files.Select(f=>f.Rows).Distinct().Count()!=1)throw Bad("Invalid partition manifest.");
            bool daily=category==EventCategory.Gold;
            if((!daily&&from.Day!=1)||to!=(daily?from.AddDays(1):from.AddMonths(1))||
               m.Partition!="p"+from.ToString(daily?"yyyyMMdd":"yyyyMM",CultureInfo.InvariantCulture))throw Bad("Invalid partition coverage.");
        }
        else throw Bad("Unknown archive kind.");
        return m;
    }
    private static bool Recoverable(Exception e)=>e is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or OverflowException or FormatException or KeyNotFoundException;
    public static async Task<Catalog> DiscoverAsync(string root,CancellationToken ct)
    {
        root=Path.GetFullPath(root);PlainDirectory(root);
        var pending=new Stack<(string,int)>();pending.Push((root,0));var entries=new List<Entry>();int dirs=0,skipped=0;bool limited=false;
        while(pending.Count>0)
        {
            ct.ThrowIfCancellationRequested();
            if(++dirs>5000||entries.Count>=1000){limited=true;break;}
            var (dir,depth)=pending.Pop();
            try
            {
                PlainDirectory(dir);
                var f=new FileInfo(Path.Combine(dir,"archive.json"));
                if(f.Exists||f.LinkTarget!=null)
                {
                    try{entries.Add(new(dir,await ReadManifestAsync(dir,ct),"목록 확인 · 미검증"));}
                    catch(Exception e) when(Recoverable(e)){entries.Add(new(dir,null,"매니페스트 오류: "+e.GetType().Name));}
                    continue;
                }
                if(depth>=8){limited=true;continue;}
                foreach(var child in new DirectoryInfo(dir).EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    if(Linked(child)){skipped++;continue;}
                    if(pending.Count+dirs>=5000){limited=true;break;}
                    pending.Push((child.FullName,depth+1));
                }
            }
            catch(Exception e) when(Recoverable(e)){skipped++;}
        }
        return new(entries.OrderBy(e=>e.Directory,StringComparer.Ordinal).ToArray(),limited,skipped);
    }
    private static async Task ReadDataAsync(string directory,DataFile file,Action<byte[]>? row,CancellationToken ct)
    {
        await using var stream=Open(directory,file.Name);
        if(stream.Length!=file.CompressedBytes||Hex(await SHA256.HashDataAsync(stream,ct))!=file.CompressedHash)throw Bad("Compressed checksum mismatch.");
        stream.Position=0;
        await using var gzip=new GZipStream(stream,CompressionMode.Decompress,true);
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var line=new MemoryStream();
        byte[] buffer=new byte[65536];long bytes=0,rows=0;int n;int lineLength=0;
        while((n=await gzip.ReadAsync(buffer,ct))>0)
        {
            ct.ThrowIfCancellationRequested();bytes=checked(bytes+n);
            if(bytes>file.PlainBytes)throw Bad("Expanded size mismatch.");
            sha.AppendData(buffer,0,n);
            for(int start=0;start<n;)
            {
                int lf=Array.IndexOf(buffer,(byte)10,start,n-start);
                int end=lf<0?n:lf;int count=end-start;lineLength=checked(lineLength+count);
                if(lineLength>MaxLine)throw Bad("Archive row exceeds 16 MiB.");
                if(row!=null)line.Write(buffer,start,count);
                if(lf>=0)
                {
                    ct.ThrowIfCancellationRequested();
                    if(lineLength==0||++rows>file.Rows)throw Bad("Archive row count mismatch.");
                    if(row!=null){row(line.ToArray());line.SetLength(0);}
                    lineLength=0;start=lf+1;
                }
                else start=n;
            }
        }
        if(bytes!=file.PlainBytes||rows!=file.Rows||lineLength!=0||Hex(sha.GetHashAndReset())!=file.PlainHash)
            throw Bad("Plain checksum, byte count or line count mismatch.");
    }
    // A valid index can eliminate decompression, not source-integrity checks. Every compressed dataset is hashed.
    private static async Task VerifyCompressedAsync(string directory,Manifest m,CancellationToken ct)
    {
        foreach(var file in m.Files)
        {
            ct.ThrowIfCancellationRequested();
            await using var stream=Open(directory,file.Name);
            if(stream.Length!=file.CompressedBytes||Hex(await SHA256.HashDataAsync(stream,ct))!=file.CompressedHash)
                throw Bad("Compressed checksum mismatch.");
        }
    }
    // MySQL's JSON column may reorder properties. .NET 8 needs the Economy discriminator first.
    private static void WriteOrdered(Utf8JsonWriter writer,JsonElement node)
    {
        if(node.ValueKind==JsonValueKind.Object)
        {
            writer.WriteStartObject();
            if(node.TryGetProperty("Type",out var type)){writer.WritePropertyName("Type");WriteOrdered(writer,type);}
            foreach(var p in node.EnumerateObject())if(p.Name!="Type"){writer.WritePropertyName(p.Name);WriteOrdered(writer,p.Value);}
            writer.WriteEndObject();
        }
        else if(node.ValueKind==JsonValueKind.Array)
        {writer.WriteStartArray();foreach(var v in node.EnumerateArray())WriteOrdered(writer,v);writer.WriteEndArray();}
        else node.WriteTo(writer);
    }
    private static EventEnvelope Parse(byte[] bytes,bool ordered)
    {
        using var doc=JsonDocument.Parse(bytes);Unique(doc.RootElement);
        if(ordered)
        {
            using var ms=new MemoryStream();
            using(var writer=new Utf8JsonWriter(ms))WriteOrdered(writer,doc.RootElement);
            bytes=ms.ToArray();
        }
        var e=JsonSerializer.Deserialize<EventEnvelope>(bytes,EventLogFormat.Json)??throw Bad("Null envelope.");
        EventLogFormat.ValidateEnvelope(e);return e;
    }
    private static DateTime Utc(JsonElement x)=>DateTime.ParseExact(x.GetString()!,"yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal);
    private static JsonElement[] Values(byte[] line,DataFile file)
    {
        using var doc=JsonDocument.Parse(line);
        if(doc.RootElement.ValueKind!=JsonValueKind.Array||doc.RootElement.GetArrayLength()!=file.Columns.Length)throw Bad("Invalid row shape.");
        return doc.RootElement.Clone().EnumerateArray().ToArray();
    }
    private static Dictionary<string,int> Indices(DataFile f)=>f.Columns.Select((c,i)=>(c.Name,i)).ToDictionary(x=>x.Name,x=>x.i,StringComparer.Ordinal);
    private static long? NullableLong(JsonElement e)=>e.ValueKind==JsonValueKind.Null?null:e.GetInt64();
    private static Row Create(EventEnvelope e,string hash,string source,Filter f,out bool match)
    {
        var x=e.Event;
        var tx=EventTransaction(x);
        var utc=x.TimestampUtc.UtcDateTime;
        match=utc>=f.FromUtc&&utc<f.ToUtc&&(f.Category==null||f.Category==x.Category)&&
            (f.Account==null||f.Account==x.AccountId)&&(f.Character==null||f.Character==x.CharacterId)&&(f.Channel==null||f.Channel==e.Source.ChannelId)&&
            (f.EventId==null||f.EventId==x.EventId)&&(f.Transaction==null||f.Transaction==tx)&&(f.Correlation==null||f.Correlation==x.CorrelationId);
        string preview="";
        if(match)
        {
            string json=JsonSerializer.Serialize(e,PreviewJson);
            match=f.Keyword.Length==0||json.Contains(f.Keyword,StringComparison.OrdinalIgnoreCase);
            if(match)preview=json.Length<=MaxPreview?json:json[..MaxPreview]+"\r\n… [미리보기 제한]";
        }
        return new(x.EventId,utc,x.Category,x.Kind,x.Result,x.AccountId,x.CharacterId,e.Source.ChannelId,tx,x.CorrelationId,hash,preview,source);
    }
    // Bounded newest-row retention, with deterministic tie-break and conflict flags.
    // Metadata is enriched only when hashes and any existing DB identity agree.
    public sealed class Accumulator
    {
        private readonly Dictionary<Guid,Row> rows=new();
        private readonly SortedSet<(DateTime Utc,Guid Id)> order=new();
        public bool Limited {get;private set;}
        public void Add(Row row)
        {
            if(rows.TryGetValue(row.EventId,out var old))
            {
                bool conflict=old.Conflict||row.Conflict||old.Hash!=row.Hash||
                    (old.LogId.HasValue&&row.LogId.HasValue&&old.LogId!=row.LogId)||
                    (old.CreatedUtc.HasValue&&row.CreatedUtc.HasValue&&old.CreatedUtc!=row.CreatedUtc);
                var sources=old.Source.Split(" + ",StringSplitOptions.None)
                    .Concat(row.Source.Split(" + ",StringSplitOptions.None)).ToHashSet(StringComparer.Ordinal);
                string source=string.Join(" + ",new[]{"현재 LogDB","DB 파티션","원본 JSONL"}.Where(sources.Contains));
                rows[row.EventId]=old with {Source=source,Conflict=conflict,LogId=conflict?old.LogId:old.LogId??row.LogId,
                    CreatedUtc=conflict?old.CreatedUtc:old.CreatedUtc??row.CreatedUtc};
                return;
            }
            var key=(row.Utc,row.EventId);
            if(rows.Count==MaxResults)
            {
                Limited=true;
                var oldest=order.Min;
                if(key.CompareTo(oldest)<=0)return;
                order.Remove(oldest);rows.Remove(oldest.Id);
            }
            rows.Add(row.EventId,row);order.Add(key);
        }
        public Row[] Snapshot()=>order.Reverse().Select(k=>rows[k.Id]).ToArray();
        public bool TryGet(Guid id,out Row row)=>rows.TryGetValue(id,out row!);
        public int Count=>rows.Count;
        internal void SetMetadata(Row row)=>rows[row.EventId]=row; // receipt enrichment does not change sort key
    }
    public static async Task<Result> SearchAsync(string root,IReadOnlyList<Entry> selection,Filter f,CancellationToken ct,
        string? indexRoot=null,bool indexOnly=false)
    {
        ValidateFilter(f);
        if(indexOnly&&string.IsNullOrWhiteSpace(indexRoot))throw new ArgumentException("Index root required.");
        if(selection.Count is <1 or >MaxArchives||selection.Select(e=>e.Directory).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=selection.Count)
            throw new ArgumentException("Invalid archive selection.");
        root=Path.GetFullPath(root);PlainDirectory(root);
        var all=new Accumulator();var errors=new List<string>();int verified=0;bool limited=false;
        int reused=0,pruned=0,built=0,rejected=0,writeFailed=0;
        foreach(var entry in selection)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rel=Path.GetRelativePath(root,Path.GetFullPath(entry.Directory));
                if(Path.IsPathRooted(rel)||rel==".."||rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Bad("Archive outside root.");
                var m=await ReadManifestAsync(entry.Directory,ct);
                if(entry.Manifest==null||JsonSerializer.Serialize(entry.Manifest)!=JsonSerializer.Serialize(m)||
                   m.GroupId!=f.GroupId||m.Database!=f.Database)throw Bad("Archive selection changed or group mismatch.");
                LogArchiveIndex? builder=null;
                if(indexRoot!=null)
                {
                    var index=LogArchiveIndex.TryLoad(indexRoot,root,entry.Directory,m,out bool invalid);
                    if(invalid)rejected++;
                    if(index!=null)
                    {
                        if(indexOnly||!index.MayMatch(f))
                        {
                            await VerifyCompressedAsync(entry.Directory,m,ct);
                            ct.ThrowIfCancellationRequested();verified++;reused++;
                            if(!indexOnly)pruned++;
                            continue;
                        }
                        reused++;
                    }
                    else builder=new LogArchiveIndex();
                }
                var local=new Accumulator();
                if(m.Kind=="AuditFile")
                {
                    var (source,prefix)=AuditIdentity(m);
                    await ReadDataAsync(entry.Directory,m.Files[0],line=>
                    {
                        var e=Parse(line,false);
                        if(e.Source!=source||EventLogFormat.Prefix(e.Event.Category)!=prefix||
                            (source.GroupId==0&&e.Event.Category is not (EventCategory.Account or EventCategory.Auth))||
                            (source.ServerRole=="ZoneServer"&&e.Event.Economy==null&&e.Event.Category is not (EventCategory.Session or EventCategory.Currency or EventCategory.GameplayAction or EventCategory.EquipOwnership or EventCategory.SaveEvidence)))throw Bad("Audit event scope mismatch.");
                        builder?.Observe(e);
                        if(indexOnly)return;
                        var row=Create(e,Hex(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(e,EventLogFormat.Json))),"원본 JSONL",f,out bool match);
                        if(match)local.Add(row);
                    },ct);
                }
                else
                {
                    var canonical=m.Files.Single(x=>x.Name=="canonical.jsonl.gz");var ci=Indices(canonical);
                    await ReadDataAsync(entry.Directory,canonical,line=>
                    {
                        var v=Values(line,canonical);JsonElement Get(string key)=>v[ci[key]];
                        var e=Parse(Encoding.UTF8.GetBytes(Get("payload").GetString()!),true);
                        var x=e.Event;var utc=Utc(Get("occurred_utc"));
                        if(e.Source.GroupId!=m.GroupId||Get("group_id").GetInt32()!=m.GroupId||e.Source.ChannelId!=Get("channel_id").GetInt32()||
                           e.Source.ZoneId!=Get("zone_id").GetInt32()||e.Source.InstanceId!=Get("instance_id").GetInt32()||
                           e.Source.ServerRole!=Get("server_role").GetString()||e.Source.RunId!=Get("run_id").GetGuid()||x.EventId!=Get("event_id").GetGuid()||e.EventVersion!=2||e.EventVersion!=Get("event_version").GetInt32()||
                           x.Category!=Tables[m.Table!]||x.Category.ToString()!=Get("category").GetString()||x.Kind.ToString()!=Get("event_kind").GetString()||
                           x.Result.ToString()!=Get("result").GetString()||x.AccountId!=NullableLong(Get("account_id"))||x.CharacterId!=NullableLong(Get("character_id"))||
                           x.CorrelationId!=(Get("correlation_id").ValueKind==JsonValueKind.Null?(Guid?)null:Get("correlation_id").GetGuid())||
                           Math.Abs((x.TimestampUtc.UtcDateTime-utc).Ticks)>9||DateOnly.FromDateTime(utc)<m.From!.Value||DateOnly.FromDateTime(utc)>=m.To!.Value)
                            throw Bad("Canonical event scope mismatch.");
                        var hash=Get("payload_hash").GetBytesFromBase64();
                        if(hash.Length!=32||!CryptographicOperations.FixedTimeEquals(hash,SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(e,EventLogFormat.Json))))
                            throw Bad("Canonical payload hash mismatch.");
                        builder?.Observe(e);
                        if(indexOnly)return;
                        var row=Create(e,Hex(hash),"DB 파티션",f,out bool match) with {CreatedUtc=Utc(Get("ingested_utc"))};
                        if(match)local.Add(row);
                    },ct);
                    var receipt=m.Files.Single(x=>x.Name=="receipt.jsonl.gz");var ri=Indices(receipt);var seen=new HashSet<Guid>();
                    await ReadDataAsync(entry.Directory,receipt,line=>
                    {
                        var v=Values(line,receipt);JsonElement Get(string key)=>v[ri[key]];
                        var idBytes=Get("event_id").GetBytesFromBase64();
                        if(idBytes.Length!=16||Get("group_id").GetInt32()!=m.GroupId||Get("category").GetString()!=Tables[m.Table!].ToString())throw Bad("Receipt scope mismatch.");
                        var id=new Guid(idBytes,bigEndian:true);
                        if(local.TryGet(id,out var row))
                        {
                            ulong logId=Get("log_id").GetUInt64();var created=Utc(Get("created_utc"));
                            if(!seen.Add(id)||logId==0||row.Hash!=Hex(Get("payload_hash").GetBytesFromBase64())||row.CreatedUtc!=created||
                               Get("event_version").GetInt32()!=2||Get("result").GetString()!=row.Result.ToString()||
                               Math.Abs((row.Utc-Utc(Get("occurred_utc"))).Ticks)>9||row.Account!=NullableLong(Get("account_id"))||
                               row.Character!=NullableLong(Get("character_id"))||row.Channel!=Get("channel_id").GetInt32())throw Bad("Receipt mismatch.");
                            local.SetMetadata(row with {LogId=logId});
                        }
                    },ct);
                    if(seen.Count!=local.Count)throw Bad("Missing receipt.");
                    foreach(var data in m.Files.Where(x=>x.Name is "legacy.jsonl.gz" or "numeric.jsonl.gz"))
                        await ReadDataAsync(entry.Directory,data,null,ct);
                }
                // Publish only after every dataset has passed integrity checks.
                ct.ThrowIfCancellationRequested();
                if(builder!=null)
                {
                    if(builder.TrySave(indexRoot!,root,entry.Directory,m,ct))built++;
                    else writeFailed++;
                }
                verified++;limited|=local.Limited;
                foreach(var row in local.Snapshot())all.Add(row);
            }
            catch(Exception e) when(Recoverable(e)){errors.Add(Path.GetFileName(entry.Directory)+": "+e.GetType().Name+" · 보관본 제외");}
        }
        return new(all.Snapshot(),verified,errors.Count,limited||all.Limited,errors.ToArray(),
            indexRoot==null?null:new IndexStats(reused,pruned,built,rejected,writeFailed));
    }
}
