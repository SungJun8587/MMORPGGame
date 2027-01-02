using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Game.Tool;

/// <summary>Read-only inventory and staged topology editing. Server CLI remains the authoritative validator.</summary>
internal static class ServerTopologyCatalog
{
    internal sealed record Row(string Role, int Group, int Channel, int Gateway, int Zone, bool Enabled,
        string Endpoint, string Database, string Redis, string? Key)
    {
        internal string Instance => FormattableString.Invariant($"g{Group:D2}:c{Channel:D2}:{(Role == "gateway" ? Gateway : Zone):D2}");
    }
    internal sealed record Store(string Kind, string Reference, string Endpoint, string Scope);
    internal sealed record Snapshot(Row[] Rows, Store[] Stores, string RedisHost, int RedisPort, int RedisDb,
        string? RedisPasswordEnv, bool HeartbeatEnabled, int Interval, int Ttl, bool Split, bool Diagnostic,
        bool CanLaunch, string RuntimeReason, string TopologyText, string Fingerprint);

    private static readonly string[] Names = { "Infrastructure.json", "ServerTopology.json", "ServerDefaults.json", "ServerSecrets.json" };
    internal static string Config(string root) => Path.Combine(root, "GameServer", "Config");
    internal static string Runtime(string root) => Path.Combine(root, "GameServer", "Runtime", "TopologyStack");
    internal static string Marker(string root) => Path.Combine(Runtime(root), "active.json");
    internal static string Script(string root, string name) => Path.Combine(root, "GameTool", "Scripts", "Server", "Process", name);
    private static InvalidDataException Bad(string field) => new("토폴로지 설정 오류: " + field);
    private static JsonObject Obj(JsonNode? n, string f) => n as JsonObject ?? throw Bad(f);
    private static JsonArray Arr(JsonNode? n, string f) => n as JsonArray ?? throw Bad(f);
    private static string Str(JsonNode? n, string f) => n is JsonValue v && v.TryGetValue<string>(out var s) &&
        !string.IsNullOrWhiteSpace(s) && s.Length <= 256 && !s.Any(char.IsControl) ? s : throw Bad(f);
    private static int Num(JsonNode? n, string f, int min = 1, int max = int.MaxValue) =>
        n is JsonValue v && v.TryGetValue<int>(out var i) && i >= min && i <= max ? i : throw Bad(f);
    private static bool Bool(JsonNode? n, string f) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw Bad(f);
    private static void Version(JsonObject n, string f) { if (Num(n["SchemaVersion"],f) != 1) throw Bad(f); }
    private static bool Local(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    private static Uri Endpoint(JsonNode? n, string f, bool https)
    {
        if (!Uri.TryCreate(Str(n,f), UriKind.Absolute, out var u) ||
            (u.Scheme != "https" && (https || u.Scheme != "http")) || u.Port is < 1 or > 65535 ||
            u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0 || u.AbsolutePath != "/") throw Bad(f);
        return u;
    }
    private static byte[][] ReadAll(string root) => Names.Select(n => UnifiedSettingsService.Read(Path.Combine(Config(root), n))).ToArray();
    private static string Fingerprint(byte[][] bytes) => string.Join(":", bytes.Select(b => Convert.ToHexString(SHA256.HashData(b))));
    internal static Snapshot Load(string root) => LoadCore(ReadAll(root), null);
    internal static Snapshot Preview(string root, string text) => LoadCore(ReadAll(root), text);

    private static Snapshot LoadCore(byte[][] bytes, string? draft)
    {
        var infra = ClientSettingsStore.Parse(bytes[0]);
        var topology = draft == null ? ClientSettingsStore.Parse(bytes[1]) : ClientSettingsStore.Parse(draft);
        var defaults = ClientSettingsStore.Parse(bytes[2]);
        // Validate names/config structure without displaying or retaining secret values.
        var secrets = ClientSettingsStore.Parse(bytes[3]);
        Version(infra,"Infrastructure"); Version(topology,"ServerTopology"); Version(defaults,"ServerDefaults"); Version(secrets,"ServerSecrets");
        foreach (string n in new[] { "AccountAuthSecretEnv", "GatewayKeyEnv", "ZoneAuthSecretEnv" }) Str(secrets[n],n);
        var mysql = Obj(infra["MySql"],"MySql"); var redis = Obj(infra["Redis"],"Redis");
        var global = Obj(topology["Global"],"Global");
        string accountRef = Str(global["GlobalDB"],"GlobalDB"), globalRedis = Str(global["Redis"],"Global.Redis");
        var stores = new List<Store>();
        var dbTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var redisTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Db(string reference, string scope)
        {
            var db = Obj(mysql[reference],"MySql reference");
            string target = $"{Str(db["Host"],"MySql.Host")}:{Num(db["Port"],"MySql.Port",1,65535)}/{Str(db["Database"],"MySql.Database")}";
            Str(db["User"],"MySql.User"); Str(db["PasswordEnv"],"MySql.PasswordEnv");
            if (!dbTargets.Add(target)) throw Bad("DB 중복");
            stores.Add(new("MySQL",reference,target,scope)); return target;
        }
        (string host, int port, int db, string? env) Redis(string reference, string scope)
        {
            var rd = Obj(redis[reference],"Redis reference");
            string host = Str(rd["Host"],"Redis.Host"); int port = Num(rd["Port"],"Redis.Port",1,65535), db = Num(rd["Database"],"Redis.Database",0,15);
            string? env = rd["PasswordEnv"] == null ? null : Str(rd["PasswordEnv"],"Redis.PasswordEnv");
            string target = $"{host}:{port}/{db}";
            if (!redisTargets.Add(target)) throw Bad("Redis DB 중복");
            stores.Add(new("Redis",reference,target,scope)); return (host,port,db,env);
        }
        var dev = Obj(defaults["Development"],"Development");
        bool split = Bool(dev["EnableSplitAccountDatabase"],"EnableSplitAccountDatabase");
        bool managed = dev["EnableManagedDatabaseNames"] != null && Bool(dev["EnableManagedDatabaseNames"],"EnableManagedDatabaseNames");
        if (managed && !split) throw Bad("관리 DB 이름은 split 개발 모드 필요");
        bool ManagedTarget(string reference, string name)
        {
            var db = Obj(mysql[reference],"MySql reference");
            return Str(db["Host"],"MySql.Host") == "127.0.0.1" && Str(db["Database"],"MySql.Database") == name;
        }
        string accountDb = Db(accountRef,"Global"); var heartbeatRedis = Redis(globalRedis,"Global");
        var account = Endpoint(Obj(global["AccountServer"],"AccountServer")["Endpoint"],"AccountServer.Endpoint",true);
        var patch = Endpoint(Obj(global["PatchServer"],"PatchServer")["Endpoint"],"PatchServer.Endpoint",false);
        var ports = new HashSet<int> { account.Port };
        if (!ports.Add(patch.Port)) throw Bad("공통 포트 중복");
        var rows = new List<Row> {
            new("account",0,0,0,0,true,account.GetLeftPart(UriPartial.Authority),accountRef,globalRedis,"server:account:01"),
            new("patch",0,0,0,0,true,patch.GetLeftPart(UriPartial.Authority),"-","-",null)
        };
        var groups = new HashSet<int>(); var gateways = new HashSet<int>(); bool localRoutes = account.IsLoopback;
        bool devDb = (managed ? ManagedTarget(accountRef,"GlobalDB") : accountDb.EndsWith("_cfg05_dev",StringComparison.OrdinalIgnoreCase)) && Local(heartbeatRedis.host);
        if (managed && !ManagedTarget(accountRef,"GlobalDB")) throw Bad("관리 DB account 이름/주소 불일치");
        int activeGroups = 0;
        foreach (var gn in Arr(topology["Groups"],"Groups"))
        {
            var g = Obj(gn,"Group"); int gid = Num(g["GroupId"],"GroupId");
            if (!groups.Add(gid)) throw Bad("GroupId 중복");
            bool ge = Bool(g["Enabled"],"Group.Enabled");
            if (ge) activeGroups++;
            string dbRef = Str(g["GameDB"],"GameDB"), redisRef = Str(g["Redis"],"Group.Redis");
            string scope = "Group " + gid; string target = Db(dbRef,scope); var rd = Redis(redisRef,scope);
            if (managed && !ManagedTarget(dbRef,FormattableString.Invariant($"GameDB{gid:D2}"))) throw Bad("관리 GameDB 이름/주소 불일치");
            if (ge) devDb &= (managed || target.EndsWith("_cfg05_dev",StringComparison.OrdinalIgnoreCase)) && Local(rd.host);
            var channels = new HashSet<int>();
            foreach (var cn in Arr(g["Channels"],"Channels"))
            {
                var c = Obj(cn,"Channel"); int cid = Num(c["ChannelId"],"ChannelId");
                if (!channels.Add(cid)) throw Bad("ChannelId 중복");
                bool enabled = ge & Bool(c["Enabled"],"Channel.Enabled");
                var gwMap = new Dictionary<int,string>();
                foreach (var wn in Arr(c["Gateways"],"Gateways"))
                {
                    var w = Obj(wn,"Gateway"); int id = Num(w["GatewayId"],"GatewayId",1,short.MaxValue);
                    if (!gateways.Add(id)) throw Bad("GatewayId 중복");
                    string host = Str(w["Host"],"Gateway.Host"), cb = Str(w["ClientBind"],"ClientBind"), zb = Str(w["ZoneBind"],"ZoneBind");
                    int cp = Num(w["ClientPort"],"ClientPort",1,65535), zp = Num(w["ZonePort"],"ZonePort",1,65535);
                    if (!ports.Add(cp) || !ports.Add(zp)) throw Bad("Gateway 포트 중복");
                    if (enabled) localRoutes &= host == "127.0.0.1" && cb == "127.0.0.1" && zb == "127.0.0.1";
                    gwMap.Add(id,$"{host}:{zp}");
                    rows.Add(new("gateway",gid,cid,id,0,enabled,$"{cb}:{cp} / {zb}:{zp}",dbRef,redisRef,
                        FormattableString.Invariant($"server:gateway:g{gid:D2}:c{cid:D2}:{id:D2}")));
                }
                if (gwMap.Count == 0) throw Bad("Gateway 없음");
                var zones = new HashSet<int>();
                foreach (var zn in Arr(c["Zones"],"Zones"))
                {
                    var z = Obj(zn,"Zone"); int zid = Num(z["ZoneId"],"ZoneId"), id = Num(z["GatewayId"],"Zone.GatewayId");
                    if (zid != 1 || !zones.Add(zid) || !gwMap.TryGetValue(id,out var dst)) throw Bad("Zone1 ID 또는 Gateway 연결");
                    rows.Add(new("zone",gid,cid,id,zid,enabled,dst,"-",redisRef,
                        FormattableString.Invariant($"server:zone:g{gid:D2}:c{cid:D2}:{zid:D2}")));
                }
                if (zones.Count == 0 || rows.Count > 128) throw Bad("Zone 없음 또는 모니터 128행 제한");
            }
            if (channels.Count == 0) throw Bad("채널 없음");
        }
        if (groups.Count == 0) throw Bad("그룹 없음");
        var hb = Obj(defaults["Heartbeat"],"Heartbeat");
        bool heartbeatEnabled = Bool(hb["Enabled"],"Heartbeat.Enabled");
        int interval = Num(hb["IntervalSeconds"],"IntervalSeconds",1,3600), ttl = Num(hb["TtlSeconds"],"TtlSeconds",1,3600);
        if (ttl <= interval) throw Bad("Heartbeat TTL");
        bool diag = dev["EnableGroupClaimDiagnostic"] != null && Bool(dev["EnableGroupClaimDiagnostic"],"EnableGroupClaimDiagnostic");
        if (diag && !split) throw Bad("그룹 점유 진단은 split 개발 모드 필요");
        var aw = rows.Where(x => x.Role == "gateway" && x.Enabled).ToArray();
        var az = rows.Where(x => x.Role == "zone" && x.Enabled).ToArray();
        bool single = activeGroups == 1 && aw.Length == 1 && az.Length == 1 &&
            aw[0].Group == 1 && aw[0].Channel == 1 && az[0].Group == 1 && az[0].Channel == 1 && aw[0].Gateway == az[0].Gateway;
        bool canLaunch = single && localRoutes && split && devDb;
        string reason = !single ? "다중/미활성 구성은 검증 전용" : !split ? "격리 split 개발 모드 필요" :
            !localRoutes || !devDb ? "개발 DB 및 loopback 조건 필요" : managed ? "관리 DB 단일 개발 구성 (실행 시 DB 이력 실검증)" : "단일 격리 개발 구성 (실행 시 CLI·DB·Redis 재검사)";
        return new(rows.ToArray(),stores.ToArray(),heartbeatRedis.host,heartbeatRedis.port,heartbeatRedis.db,heartbeatRedis.env,
            heartbeatEnabled,interval,ttl,split,diag,canLaunch,reason,topology.ToJsonString(ClientSettingsStore.Pretty),Fingerprint(bytes));
    }

    internal static bool HasLocalServerProcess()
    {
        foreach (string name in new[] { "Game.AccountServer","Game.GatewayServer","Game.ZoneServer" })
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Length != 0) return true; }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        return false;
    }

    internal static string SaveTopology(string root, Snapshot expected, string draft)
    {
        string runtime = Runtime(root);
        Directory.CreateDirectory(runtime);
        using var guard = new FileStream(Path.Combine(runtime,"supervisor.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        if (File.Exists(Marker(root)) || HasLocalServerProcess()) throw new InvalidOperationException("서버 실행/복구 기록이 남아 있어 토폴로지 수정 불가");
        var bytes = ReadAll(root);
        if (Fingerprint(bytes) != expected.Fingerprint) throw new IOException("외부 설정 변경 감지: 다시 읽으세요.");
        var candidate = LoadCore(bytes,draft);
        var encoded = new UTF8Encoding(false).GetBytes(candidate.TopologyText + Environment.NewLine);
        if (encoded.Length > 2 * 1024 * 1024) throw new IOException("설정 크기 제한");
        if (bytes[1].AsSpan().SequenceEqual(encoded)) throw new InvalidOperationException("변경 없음");
        string path = Path.Combine(Config(root),Names[1]), tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string backupDir = Path.Combine(runtime,"ConfigBackups"); Directory.CreateDirectory(backupDir);
        string backup = Path.Combine(backupDir,"ServerTopology-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllBytes(tmp,encoded);
            if (Fingerprint(ReadAll(root)) != expected.Fingerprint || File.Exists(Marker(root)) || HasLocalServerProcess())
                throw new IOException("저장 직전 설정 또는 서버 상태 변경");
            File.Replace(tmp,path,backup);
            return backup;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
