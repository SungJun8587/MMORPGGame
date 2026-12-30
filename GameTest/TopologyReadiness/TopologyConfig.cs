using System.Text.Json.Nodes;
using System.Security.Cryptography;
using MySqlConnector;
using StackExchange.Redis;
using Game.ZoneCommon;

internal sealed record ChannelPlan(int Group, int Id, bool Active, int Gateway, int[] Zones);
internal sealed record Group(int Id, bool Enabled, string Db, string Redis, ChannelPlan[] Channels);
internal sealed class TopologyConfig
{
    internal readonly string ConfigDir, AccountDb, GlobalRedis, ScopedRoot, LegacyRoot, Fingerprint;
    internal readonly Group[] Groups;
    private readonly JsonObject mysql, redis;
    private static readonly string[] Names={"Infrastructure.json","ServerTopology.json","ServerDefaults.json","ServerSecrets.json"};
    internal static string Hash(string dir) => string.Join(":",Names.Select(n=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir,n))))));
    private static JsonNode Load(string dir,string name)=>JsonNode.Parse(File.ReadAllText(Path.Combine(dir,name))) ?? throw new InvalidDataException();
    private static string Text(JsonNode? n)=>n?.GetValue<string>() is string s && !string.IsNullOrWhiteSpace(s) ? s : throw new InvalidDataException();
    private static int Id(JsonNode? n,int max=int.MaxValue)=>n?.GetValue<int>() is int v && v>0 && v<=max ? v : throw new InvalidDataException();
    private static bool Flag(JsonNode? n)=>n?.GetValue<bool>() ?? throw new InvalidDataException();
    private static JsonArray Arr(JsonNode? n)=>n as JsonArray ?? throw new InvalidDataException();
    private static JsonObject Obj(JsonNode? n)=>n as JsonObject ?? throw new InvalidDataException();
    internal TopologyConfig(string path)
    {
        ConfigDir=Path.GetFullPath(path); Fingerprint=Hash(ConfigDir);
        var i=Load(ConfigDir,Names[0]); var t=Load(ConfigDir,Names[1]); var d=Load(ConfigDir,Names[2]); var s=Load(ConfigDir,Names[3]);
        if(new[]{i,t,d,s}.Any(x=>x["SchemaVersion"]?.GetValue<int>()!=1)) throw new InvalidDataException();
        mysql=Obj(i["MySql"]); redis=Obj(i["Redis"]);
        AccountDb=Text(t["Global"]?["AccountDB"]); GlobalRedis=Text(t["Global"]?["Redis"]);
        var gids=new HashSet<int>(); var gwids=new HashSet<int>(); var ports=new HashSet<int>();
        foreach(string role in new[]{"AccountServer","PatchServer"})
        {
            var uri=new Uri(Text(t["Global"]?[role]?["Endpoint"]));
            if(!ports.Add(uri.Port)) throw new InvalidDataException();
        }
        var result=new List<Group>();
        var dbRefs=new HashSet<string>(StringComparer.OrdinalIgnoreCase){AccountDb};
        var redisRefs=new HashSet<string>(StringComparer.OrdinalIgnoreCase){GlobalRedis};
        foreach(var g in Arr(t["Groups"]))
        {
            int gid=Id(g?["GroupId"]); bool enabled=Flag(g?["Enabled"]);
            string db=Text(g?["GameDB"]), r=Text(g?["Redis"]);
            if(!gids.Add(gid)||!dbRefs.Add(db)||!redisRefs.Add(r)) throw new InvalidDataException();
            var channels=new List<ChannelPlan>(); var cids=new HashSet<int>();
            foreach(var c in Arr(g?["Channels"]))
            {
                int cid=Id(c?["ChannelId"]); bool active=enabled & Flag(c?["Enabled"]);
                if(!cids.Add(cid)) throw new InvalidDataException();
                var gateways=Arr(c?["Gateways"]);
                if(gateways.Count!=1) throw new InvalidDataException(); // one gateway / channel architecture
                var gw=gateways[0]; int gateway=Id(gw?["GatewayId"]);
                if(!gwids.Add(gateway)||!ports.Add(Id(gw?["ClientPort"],65535))||!ports.Add(Id(gw?["ZonePort"],65535))) throw new InvalidDataException();
                var zones=new HashSet<int>();
                foreach(var z in Arr(c?["Zones"]))
                    if(Id(z?["GatewayId"])!=gateway || !zones.Add(Id(z?["ZoneId"]))) throw new InvalidDataException();
                if(zones.Count==0) throw new InvalidDataException();
                channels.Add(new(gid,cid,active,gateway,zones.Order().ToArray()));
            }
            if(channels.Count==0) throw new InvalidDataException();
            result.Add(new(gid,enabled,db,r,channels.ToArray()));
        }
        if(result.Count==0 || result.Count>64 || result.Sum(g=>g.Channels.Length)>256) throw new InvalidDataException();
        Groups=result.ToArray();
        var dbTargets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string r in dbRefs)
        {
            var n=Obj(mysql[r]); string host=Text(n["Host"]); int port=Id(n["Port"],65535); string database=Text(n["Database"]);
            Text(n["User"]); Text(n["PasswordEnv"]);
            if(!dbTargets.Add($"{host}:{port}/{database}")) throw new InvalidDataException();
        }
        var redisTargets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string r in redisRefs)
        {
            var n=Obj(redis[r]); string host=Text(n["Host"]); int port=Id(n["Port"],65535); int db=n["Database"]?.GetValue<int>()??-1;
            if(db<0||db>15||!redisTargets.Add($"{host}:{port}/{db}")) throw new InvalidDataException();
        }
        ScopedRoot=d["Development"]?["ScopedRecoveryRoot"]?.GetValue<string>()??"";
        string legacy=d["ZoneServer"]?["Options"]?["RecoveryDirectory"]?.GetValue<string>()??"Recovery";
        LegacyRoot=Path.GetFullPath(legacy,Path.GetDirectoryName(ConfigDir)!);
        if(ScopedRoot.Length>0 && !Path.IsPathFullyQualified(ScopedRoot)) throw new InvalidDataException();
        if(Hash(ConfigDir)!=Fingerprint) throw new InvalidDataException();
    }
    private static string Password(JsonNode? name)
    {
        if(name==null) return "";
        return Environment.GetEnvironmentVariable(Text(name)) is string s && !string.IsNullOrWhiteSpace(s)
            ? s : throw new InvalidOperationException("CredentialMissing");
    }
    internal MySqlConnectionStringBuilder MySql(string reference)
    {
        var n=Obj(mysql[reference]);
        return new MySqlConnectionStringBuilder {Server=Text(n["Host"]),Port=(uint)Id(n["Port"],65535),
            Database=Text(n["Database"]),UserID=Text(n["User"]),Password=Password(n["PasswordEnv"]),
            Pooling=false,ConnectionTimeout=5,DefaultCommandTimeout=5};
    }
    internal ConfigurationOptions Redis(string reference)
    {
        var n=Obj(redis[reference]);
        var c=new ConfigurationOptions {Password=Password(n["PasswordEnv"]),DefaultDatabase=n["Database"]!.GetValue<int>(),
            AbortOnConnectFail=true,ConnectTimeout=4000,SyncTimeout=4000,AsyncTimeout=4000,ConnectRetry=0,AllowAdmin=false};
        c.EndPoints.Add(Text(n["Host"]),Id(n["Port"],65535)); return c;
    }
}
