using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.EventLog;
using Game.LogServer;

static void Check(bool ok,string name){if(!ok)throw new InvalidOperationException(name);Console.WriteLine("PASS: "+name);}
var root=Path.Combine(Path.GetTempPath(),"log-archive-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var cacheRoot=root+"-index";
try
{
    var policyPath=Path.Combine(root,"policy.json");
    File.WriteAllText(policyPath,"""{"Version":1,"Enabled":true,"Defaults":{"GoldDays":90,"OtherMonths":8,"AuditFileDays":40},"Groups":{"1":{"GoldDays":30}}}""");
    var policy=LogRetentionPolicy.Load(policyPath);
    Check(policy.ForGroup(1).GoldDays==30&&policy.ForGroup(1).OtherMonths==8&&policy.ForGroup(1).AuditFileDays==40,"group override inheritance");
    var today=new DateOnly(2028,3,1);
    Check(policy.ForGroup(1).GoldCutoff(today)==new DateOnly(2028,1,31),"leap year rolling UTC days");
    Check(policy.ForGroup(1).OtherCutoff(today)==new DateOnly(2027,7,1),"monthly UTC cutoff");
    bool rejected=false;try{ArchiveSafety.SafeJoin(root,"../outside");}catch(InvalidDataException){rejected=true;}
    Check(rejected,"path escape rejected");
    var dir=Path.Combine(root,"archive");Directory.CreateDirectory(dir);
    byte[] original=Encoding.UTF8.GetBytes("{\"사유\":\"골드\"}\n");
    string relative="Group01/ZoneServer/Channel01-Zone01-Instance01/Run-11111111111111111111111111111111/GOLD-20270101.jsonl";
    string dataPath=Path.Combine(dir,"audit.jsonl.gz");
    await using(var output=new FileStream(dataPath,FileMode.CreateNew))
    await using(var gzip=new GZipStream(output,CompressionLevel.Optimal))await gzip.WriteAsync(original);
    var entry=await ArchiveSafety.DescribeAsync(dir,"audit.jsonl.gz",1,original.Length,ArchiveSafety.Hex(SHA256.HashData(original)),[],default);
    await ArchiveSafety.WriteManifestAsync(dir,new(ArchiveSafety.Version,"AuditFile",1,"log_group01",DateTimeOffset.UtcNow,null,null,null,null,relative,
        ArchiveSafety.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(relative))),[entry]),default);
    var manifest=await ArchiveSafety.ReadVerifiedAsync(dir,default);
    Check(manifest.Files[0].PlainHash==entry.PlainHash,"gzip round-trip checksum");
    File.AppendAllText(dataPath,"tampered");
    rejected=false;try{await ArchiveSafety.ReadVerifiedAsync(dir,default);}catch(InvalidDataException){rejected=true;}
    Check(rejected,"modified gzip rejected");
    // Exercise the actual archive consumer against producer-generated manifests.
    var source=new EventSource("ZoneServer",1,1,1,1,Guid.Parse("11111111-1111-1111-1111-111111111111"));
    var when=new DateTimeOffset(2027,1,1,12,0,0,TimeSpan.Zero);
    var txid=Guid.NewGuid();var eid=Guid.NewGuid();
    var ev=new ServiceEvent(eid,when,EventKind.CurrencyMovement,EventResult.Success,7,9,
        Economy:new CurrencyMovement(txid,1,CurrencyType.Gold,AssetOperation.Gain,AssetFlowType.Create,CurrencyReason.MonsterDrop,5,10,15));
    var envelope=new EventEnvelope(2,source,ev);
    byte[] canonicalPayload=JsonSerializer.SerializeToUtf8Bytes(envelope,EventLogFormat.Json);
    byte[] payloadHash=SHA256.HashData(canonicalPayload);
    async Task<ArchiveSafety.DataFile> Data(string folder,string name,byte[] line,string[] cols)
    {
        byte[] raw=[..line,10];
        await using(var output=new FileStream(Path.Combine(folder,name),FileMode.CreateNew))
        await using(var zip=new GZipStream(output,CompressionLevel.Optimal))await zip.WriteAsync(raw);
        return await ArchiveSafety.DescribeAsync(folder,name,1,raw.Length,ArchiveSafety.Hex(SHA256.HashData(raw)),cols.Select(c=>new ArchiveSafety.Column(c,"TEST")).ToArray(),default);
    }
    async Task<string> Audit(string name,EventEnvelope e)
    {
        string path=Path.Combine(root,name);Directory.CreateDirectory(path);
        var data=await Data(path,"audit.jsonl.gz",JsonSerializer.SerializeToUtf8Bytes(e,EventLogFormat.Json),[]);
        await ArchiveSafety.WriteManifestAsync(path,new(1,"AuditFile",1,"log_group01",DateTimeOffset.UtcNow,null,null,null,null,relative,
          ArchiveSafety.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(relative))),[data]),default);
        return path;
    }
    string audit=await Audit("audit-good",envelope);
    string clone=await Audit("audit-copy",envelope);
    string conflict=await Audit("audit-conflict",envelope with {Event=ev with {Economy=((CurrencyMovement)ev.Economy!) with {Delta=6,BalanceAfter=16}}});
    string partition=Path.Combine(root,"partition");Directory.CreateDirectory(partition);
    // Explicitly move the polymorphic discriminator after another property, just as MySQL JSON can do.
    string reordered=Encoding.UTF8.GetString(canonicalPayload).Replace("\"Type\":\"Currency\",","").Replace("\"CurrencyType\":\"Gold\",","\"CurrencyType\":\"Gold\",\"Type\":\"Currency\",");
    string stamp="2027-01-01 12:00:00.000000",created="2027-01-01 12:00:01.000000";
    var canonical=await Data(partition,"canonical.jsonl.gz",JsonSerializer.SerializeToUtf8Bytes(new object?[]{eid,2,stamp,"Gold","CurrencyMovement","Success","ZoneServer",1,1,1,1,source.RunId,7L,9L,null,reordered,payloadHash,created}),
        ["event_id","event_version","occurred_utc","category","event_kind","result","server_role","group_id","channel_id","zone_id","instance_id","run_id","account_id","character_id","correlation_id","payload","payload_hash","ingested_utc"]);
    var receipt=await Data(partition,"receipt.jsonl.gz",JsonSerializer.SerializeToUtf8Bytes(new object?[]{eid.ToByteArray(bigEndian:true),42UL,payloadHash,1,"Gold",2,"Success",stamp,created,7L,9L,1}),
        ["event_id","log_id","payload_hash","group_id","category","event_version","result","occurred_utc","created_utc","account_id","character_id","channel_id"]);
    var legacy=await Data(partition,"legacy.jsonl.gz",Encoding.UTF8.GetBytes("[1]"),["dummy"]);
    var numeric=await Data(partition,"numeric.jsonl.gz",Encoding.UTF8.GetBytes("[1]"),["dummy"]);
    await ArchiveSafety.WriteManifestAsync(partition,new(1,"DbPartition",1,"log_group01",DateTimeOffset.UtcNow,"gold_logs_numeric","p20270101",
        new DateOnly(2027,1,1),new DateOnly(2027,1,2),null,null,[canonical,receipt,legacy,numeric]),default);
    var catalog=await LogArchiveSearch.DiscoverAsync(root,default);
    LogArchiveSearch.Entry Find(string path)=>catalog.Entries.Single(x=>x.Directory==path);
    var filter=new LogArchiveSearch.Filter(1,"log_group01",when.UtcDateTime.AddDays(-1),when.UtcDateTime.AddDays(1),EventCategory.Gold,7,9,1,eid,txid,null,"MonsterDrop");
    var combined=await LogArchiveSearch.SearchAsync(root,[Find(audit),Find(clone),Find(partition)],filter,default);
    Check(combined.Verified==3&&combined.Rows.Length==1&&combined.Rows[0].LogId==42&&!combined.Rows[0].Conflict,"archive merge, receipt, filters and MySQL reordered JSON");
    var mismatch=await LogArchiveSearch.SearchAsync(root,[Find(audit),Find(conflict)],filter,default);
    Check(mismatch.Rows.Length==1&&mismatch.Rows[0].Conflict,"conflicting hashes flagged");
    var wrongGroup=await LogArchiveSearch.SearchAsync(root,[Find(audit)],filter with {GroupId=2},default);
    Check(wrongGroup.Failed==1&&wrongGroup.Rows.Length==0,"group mismatch excluded");
    // First scan builds a full file-level index, including events not selected by this filter.
    var absent=filter with {Account=999};
    var initialIndex=await LogArchiveSearch.SearchAsync(root,[Find(audit),Find(partition)],absent,default,cacheRoot);
    Check(initialIndex.Index?.Built==2&&initialIndex.Rows.Length==0&&initialIndex.Verified==2,"automatic index build across archive types");
    var cached=await LogArchiveSearch.SearchAsync(root,[Find(audit),Find(partition)],absent,default,cacheRoot);
    Check(cached.Index?.Reused==2&&cached.Index.Pruned==2&&cached.Rows.Length==0&&cached.Verified==2,"negative index with compressed checks");
    var indexedMatch=await LogArchiveSearch.SearchAsync(root,[Find(audit),Find(partition)],filter,default,cacheRoot);
    Check(indexedMatch.Index?.Reused==2&&indexedMatch.Index.Pruned==0&&indexedMatch.Rows.Length==1&&indexedMatch.Rows[0].LogId==42,"index positive path preserves dedup and receipts");
    var keywordMiss=await LogArchiveSearch.SearchAsync(root,[Find(audit)],filter with {Keyword="not-found"},default,cacheRoot);
    Check(keywordMiss.Index?.Pruned==0&&keywordMiss.Rows.Length==0,"keyword never causes index pruning");
    var earlier=await LogArchiveSearch.SearchAsync(root,[Find(audit)],filter with {FromUtc=when.UtcDateTime.AddDays(-3),ToUtc=when.UtcDateTime.AddDays(-2)},default,cacheRoot);
    Check(earlier.Index?.Pruned==1&&earlier.Rows.Length==0,"UTC range pruning");
    var prebuild=await LogArchiveSearch.SearchAsync(root,[Find(clone)],filter,default,cacheRoot,indexOnly:true);
    Check(prebuild.Index?.Built==1&&prebuild.Rows.Length==0,"explicit index-only build");
    string auditKey=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(audit)))));
    string indexFile=Path.Combine(cacheRoot,"Group01","log_group01",auditKey+".idx");
    var bytes=File.ReadAllBytes(indexFile);bytes[100]^=1;File.WriteAllBytes(indexFile,bytes);
    var rebuilt=await LogArchiveSearch.SearchAsync(root,[Find(audit)],filter,default,cacheRoot);
    Check(rebuilt.Index?.Rejected==1&&rebuilt.Index.Built==1&&rebuilt.Rows.Length==1,"corrupt cache rebuild and streaming result");
    var manifestPath=Path.Combine(audit,"archive.json");
    var changedManifest=Find(audit).Manifest! with {CreatedUtc=Find(audit).Manifest!.CreatedUtc.AddSeconds(1)};
    File.WriteAllText(manifestPath,JsonSerializer.Serialize(changedManifest));
    var newEntry=(await LogArchiveSearch.DiscoverAsync(root,default)).Entries.Single(x=>x.Directory==audit);
    var stale=await LogArchiveSearch.SearchAsync(root,[newEntry],filter,default,cacheRoot);
    Check(stale.Index?.Rejected==1&&stale.Index.Built==1&&stale.Rows.Length==1,"changed manifest invalidates only its cache");
    var unsafeCache=await LogArchiveSearch.SearchAsync(root,[newEntry],filter,default,Path.Combine(root,"bad-cache"));
    Check(unsafeCache.Index?.WriteFailed==1&&unsafeCache.Rows.Length==1&&!Directory.Exists(Path.Combine(root,"bad-cache")),"archive-root cache rejected, results preserved");
    File.AppendAllText(Path.Combine(partition,"numeric.jsonl.gz"),"tampered");
    var prunedDamaged=await LogArchiveSearch.SearchAsync(root,[Find(partition)],absent,default,cacheRoot);
    Check(prunedDamaged.Failed==1&&prunedDamaged.Rows.Length==0&&prunedDamaged.Index?.Pruned==0,"index cannot hide damaged compressed dataset");
    var damaged=await LogArchiveSearch.SearchAsync(root,[Find(partition)],filter,default);
    Check(damaged.Failed==1&&damaged.Rows.Length==0,"late dataset failure discards staged rows");
    using var cancelled=new CancellationTokenSource();cancelled.Cancel();
    bool wasCancelled=false;try{await LogArchiveSearch.SearchAsync(root,[Find(audit)],filter,cancelled.Token);}catch(OperationCanceledException){wasCancelled=true;}
    Check(wasCancelled,"cancellation propagates");
    var bad=Path.Combine(root,"incomplete");Directory.CreateDirectory(bad);
    rejected=false;try{await ArchiveSafety.ReadVerifiedAsync(bad,default);}catch(IOException){rejected=true;}
    Check(rejected,"missing manifest rejected");
}
finally{Directory.Delete(root,true);if(Directory.Exists(cacheRoot))Directory.Delete(cacheRoot,true);}
