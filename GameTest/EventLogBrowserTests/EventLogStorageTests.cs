using System.Security.Cryptography;
using System.Text;
using Game.Tool;
using static Game.Tool.EventLogStorageManager;

internal static class EventLogStorageTests
{
    private static void Check(bool pass,string name){if(!pass)throw new InvalidOperationException(name);Console.WriteLine("PASS: "+name);}
    internal static async Task Run()
    {
        var root=Path.Combine(Path.GetTempPath(),"el14-storage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var target=new EventLogBrowserService.Target(1,"log_group01","127.0.0.1",3306,"writer",true);
        var targets=new[]{target};
        try
        {
            string cfg=Path.Combine(root,"config");Directory.CreateDirectory(cfg);
            string policy=Path.Combine(cfg,"LogRetention.json");
            string original="""{"Version":1,"Enabled":false,"Defaults":{"GoldDays":90,"OtherMonths":12,"AuditFileDays":30},"Groups":{"1":{"GoldDays":45}}}""";
            File.WriteAllText(policy,original);
            var snap=ReadPolicy(cfg);var p=PreviewPolicy(snap.Text,targets,new DateOnly(2027,1,1));
            Check(p.Rows.Single().GoldDays==45&&p.Rows.Single().OtherMonths==12,"group inheritance preview");
            string backup=SavePolicy(snap,p.Json.Replace("\"GoldDays\": 45","\"GoldDays\": 60"),targets,default);
            Check(File.ReadAllText(backup)==original&&ReadPolicy(cfg).Text.Contains("60"),"backup and verified policy replacement");
            bool rejected=false;try{SavePolicy(snap,p.Json,targets,default);}catch(IOException){rejected=true;}
            Check(rejected,"stale policy rejected");
            rejected=false;try{PreviewPolicy("""{"Version":1,"Enabled":false,"AllowFileQuarantine":true}""",targets,new DateOnly(2027,1,1));}catch(InvalidDataException){rejected=true;}
            Check(rejected,"quarantine incompatible policy rejected");
            string audit=Path.Combine(root,"audit"),file=Path.Combine(audit,"Group01","ZoneServer","Channel01-Zone01-Instance01","Run-11111111111111111111111111111111","GOLD-20270101.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,"test");
            var inventory=await ScanAsync([new("원본 JSONL",audit)],targets,default);
            Check(inventory.Usage.Single().Group=="Group01"&&inventory.Usage.Single().Category=="GOLD"&&inventory.Usage.Single().Bytes==4,"actual file length and group category");
            rejected=false;try{await ScanAsync([new("원본 JSONL",audit),new("아카이브",Path.Combine(audit,"Group01"))],targets,default);}catch(ArgumentException){rejected=true;}
            Check(rejected,"overlapping roots rejected");
            string cache=Path.Combine(root,"index"),scope=Path.Combine(cache,"Group01","log_group01");Directory.CreateDirectory(scope);
            string BuildCache(string seed)
            {
                byte[] key=SHA256.HashData(Encoding.UTF8.GetBytes(seed)),data=new byte[IndexBytes];"ELIX"u8.CopyTo(data);
                data[4]=1;key.CopyTo(data,40);
                var path=Path.Combine(scope,Convert.ToHexString(key)+".idx");File.WriteAllBytes(path,data);File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-100));return path;
            }
            var old=BuildCache("old");var changed=BuildCache("changed");
            string unrelated=Path.Combine(scope,"other.idx");File.WriteAllText(unrelated,"not our cache");File.SetLastWriteTimeUtc(unrelated,DateTime.UtcNow.AddDays(-100));
            var plan=PreviewCleanup(cache,target,90,default);
            Check(plan.Candidates.Length==2&&!plan.Candidates.Any(x=>x.Path==unrelated),"cache preview strict identity");
            File.AppendAllText(changed,"changed");
            if(new DriveInfo(Path.GetPathRoot(scope)!).DriveType==DriveType.Fixed)
            {
                var applied=ApplyCleanup(cache,target,plan,plan.Candidates,default);
                Check(applied.Removed==1&&applied.Errors.Length==1&&!File.Exists(old)&&File.Exists(changed)&&File.Exists(unrelated)&&File.Exists(file),"cleanup only unchanged reviewed derived cache");
            }
            Check(Warning(100L*1073741824,5L*1073741824).StartsWith("주의"),"disk warning");
        }
        finally{Directory.Delete(root,true);}
    }
}
