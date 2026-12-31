using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Data;
using MySqlConnector;

internal sealed record Store(string Ref,bool Account,string Host,uint Port,string Database,string User,string PasswordEnv)
{
    internal MySqlConnectionStringBuilder Connection(bool admin,bool database)
    {
        string user=admin?Plan.Env("MMO_DB_ADMIN_USER"):User;
        string password=Plan.Env(admin?"MMO_DB_ADMIN_PASSWORD":PasswordEnv);
        return new MySqlConnectionStringBuilder{Server=Host,Port=Port,Database=database?Database:"",
            UserID=user,Password=password,Pooling=false,ConnectionTimeout=8,DefaultCommandTimeout=30,
            AllowUserVariables=true, SslMode=MySqlSslMode.Required};
    }
}
internal sealed record Migration(int Version,string Name,string Text,string Hash);
// Only explicitly constructed, sanitized diagnostic messages may be printed.
internal sealed class ProvisioningDiagnosticException(string code,string detail):Exception(detail)
{
    internal string Code {get;}=code;
}

internal sealed class Plan
{
    internal const int CleanupVersion=45;
    internal Store[] Stores {get;}
    internal Migration[] Account {get;}
    internal Migration[] Game {get;}
    private static ProvisioningDiagnosticException Fail(string code,string detail)=>new(code,detail);
    internal static string Id(string value,string field="identifier")
    {
        if(!Regex.IsMatch(value,@"\A[A-Za-z0-9_]{1,64}\z")) throw Fail("CFG-ID",field+": expected 1-64 ASCII letters, digits or underscores.");
        return value;
    }
    internal static string Q(string id)=>"`"+Id(id)+"`";
    internal static string Env(string name)=>Environment.GetEnvironmentVariable(name) is string s&&!string.IsNullOrWhiteSpace(s)
        ?s:throw Fail("CFG-ENV","Required environment variable not set: "+Id(name));
    private static string S(JsonNode? n,string field)
    {
        if(n is not JsonValue v||!v.TryGetValue<string>(out var value)||string.IsNullOrWhiteSpace(value))
            throw Fail("CFG-FIELD",field+": missing or not a nonempty string.");
        return value;
    }
    private static int I(JsonNode? n,string field)
    {
        if(n is not JsonValue v||!v.TryGetValue<int>(out int value))
            throw Fail("CFG-FIELD",field+": missing or not an integer.");
        return value;
    }
    private static JsonObject O(JsonNode? n,string field)=>n as JsonObject??throw Fail("CFG-FIELD",field+": expected an object.");
    private static JsonArray A(JsonNode? n,string field)=>n as JsonArray??throw Fail("CFG-FIELD",field+": expected an array.");
    private static JsonObject Load(string directory,string name,string versionKey)
    {
        string path=Path.Combine(directory,name);
        JsonObject doc;
        try{doc=O(JsonNode.Parse(File.ReadAllText(path)),name);}
        catch(JsonException ex){throw Fail("CFG-JSON",$"{name}: invalid JSON at line {(ex.LineNumber??0)+1}, byte {(ex.BytePositionInLine??0)+1}.");}
        catch(IOException){throw Fail("CFG-FILE",name+": missing or unreadable.");}
        catch(UnauthorizedAccessException){throw Fail("CFG-FILE",name+": access denied.");}
        if(I(doc[versionKey],name+"."+versionKey)!=1)throw Fail("CFG-VERSION",name+": expected schema version 1.");
        return doc;
    }
    internal Plan(string config,string persistence)
    {
        Console.WriteLine("[PLAN] Checking Infrastructure.json and ServerTopology.json...");
        var inf=Load(config,"Infrastructure.json","SchemaVersion");
        var top=Load(config,"ServerTopology.json","SchemaVersion");
        var mysql=O(inf["MySql"],"Infrastructure.json.MySql");
        var redis=O(inf["Redis"],"Infrastructure.json.Redis");
        var global=O(top["Global"],"ServerTopology.json.Global");
        var refs=new List<(string,bool)>{(Id(S(global["AccountDB"],"Global.AccountDB"),"Global.AccountDB"),true)};
        var rr=new List<string>{Id(S(global["Redis"],"Global.Redis"),"Global.Redis")};
        int gi=0;
        foreach(var item in A(top["Groups"],"ServerTopology.json.Groups"))
        {
            string label=$"Groups[{gi++}]";
            var g=O(item,label);
            refs.Add((Id(S(g["GameDB"],label+".GameDB"),label+".GameDB"),false));
            rr.Add(Id(S(g["Redis"],label+".Redis"),label+".Redis"));
        }
        if(refs.Count<2||refs.Count>65)throw Fail("CFG-GROUPS","ServerTopology.json: expected 1-64 groups.");
        if(refs.Select(r=>r.Item1).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=refs.Count)
            throw Fail("CFG-DB-REF","ServerTopology.json: AccountDB and group GameDB references must be distinct.");
        var targets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var users=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list=new List<Store>();
        foreach(var (reference,account) in refs)
        {
            string label="Infrastructure.json.MySql."+reference;
            var x=O(mysql[reference],label);
            string host=S(x["Host"],label+".Host"); int port=I(x["Port"],label+".Port");
            if(host!="127.0.0.1"||port<1||port>65535)throw Fail("CFG-MYSQL-ENDPOINT",label+": requires Host=127.0.0.1 and port 1-65535.");
            string db=Id(S(x["Database"],label+".Database"),label+".Database");
            string user=Id(S(x["User"],label+".User"),label+".User");
            string env=Id(S(x["PasswordEnv"],label+".PasswordEnv"),label+".PasswordEnv");
            if(user.Equals("root",StringComparison.OrdinalIgnoreCase))throw Fail("CFG-MYSQL-ROOT",label+".User: use a dedicated application user (not root).");
            if(new[]{"mysql","sys","information_schema","performance_schema"}.Contains(db,StringComparer.OrdinalIgnoreCase))
                throw Fail("CFG-MYSQL-SYSTEM",label+".Database: system database is forbidden.");
            if(!targets.Add($"{host}:{port}/{db}"))throw Fail("CFG-MYSQL-DUP-DB",label+": duplicate database endpoint/name.");
            if(!users.Add($"{host}:{port}/{user}"))throw Fail("CFG-MYSQL-DUP-USER",label+": application DB user is shared; use distinct users per MySQL endpoint.");
            if(x["Password"]!=null)throw Fail("CFG-MYSQL-PASSWORD",label+": remove literal Password; use PasswordEnv.");
            list.Add(new(reference,account,host,(uint)port,db,user,env));
            Console.WriteLine("[PASS] "+label);
        }
        var rtargets=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string reference in rr)
        {
            string label="Infrastructure.json.Redis."+reference;
            var x=O(redis[reference],label);
            int port=I(x["Port"],label+".Port"),index=I(x["Database"],label+".Database");
            string host=S(x["Host"],label+".Host");
            if(port<1||port>65535||index<0||index>15)throw Fail("CFG-REDIS-RANGE",label+": expected port 1-65535 and Database 0-15.");
            if(!rtargets.Add($"{host}:{port}/{index}"))throw Fail("CFG-REDIS-DUP",label+": endpoint and DB index already assigned. Use distinct DB indexes on a shared Redis endpoint.");
            Console.WriteLine("[PASS] "+label);
        }
        Stores=list.ToArray();
        Console.WriteLine("[PLAN] Checking DatabaseMigrationPlan.json and SQL files...");
        var manifest=Load(Path.Combine(persistence,"Config"),"DatabaseMigrationPlan.json","schemaVersion");
        Account=Read("account","Schema/Account",1);Game=Read("game","Schema/Game",CleanupVersion);
        Console.WriteLine("[PASS] Account and game migration manifest: 46 SQL files verified.");
        Migration[] Read(string role,string directory,int expected)
        {
            var part=O(manifest[role],"DatabaseMigrationPlan.json."+role);
            if(S(part["directory"],role+".directory")!=directory)throw Fail("CFG-SQL-DIR",role+": expected "+directory+".");
            var migrations=new List<Migration>();
            foreach(var item in A(part["scripts"],role+".scripts"))
            {
                string label=$"{role}.scripts[{migrations.Count}]";
                var n=O(item,label);
                int version=I(n["version"],label+".version");
                string name=S(n["file"],label+".file");
                if(!Regex.IsMatch(name,@"\A[0-9]+_[A-Za-z0-9_]+\.sql\z")||Path.GetFileName(name)!=name||
                    !SqlScript.TryParseFileName(name,out int v,out string shortName)||v!=version||version!=migrations.Count+1)
                    throw Fail("CFG-SQL-VERSION",label+": invalid filename or migration version sequence.");
                string scriptDirectory=directory;
                if(role=="game"&&version==CleanupVersion)
                {
                    if(name!="045_remove_legacy_auth_tables.sql"||S(n["directory"],label+".directory")!="Schema/ManagedGame")
                        throw Fail("CFG-SQL-DIR",label+": cleanup must be in Schema/ManagedGame.");
                    scriptDirectory="Schema/ManagedGame";
                }
                else if(n["directory"]!=null)throw Fail("CFG-SQL-DIR",label+": unexpected directory override.");
                string text;
                try{text=File.ReadAllText(Path.Combine(persistence,scriptDirectory,name));}
                catch(IOException){throw Fail("CFG-SQL-FILE",scriptDirectory+"/"+name+": missing or unreadable.");}
                catch(UnauthorizedAccessException){throw Fail("CFG-SQL-FILE",scriptDirectory+"/"+name+": access denied.");}
                string hash=SqlScript.Checksum(text);
                string declared=S(n["sha256"],label+".sha256");
                if(!Regex.IsMatch(declared,@"\A[0-9a-f]{64}\z"))throw Fail("CFG-SQL-HASH-FORMAT",scriptDirectory+"/"+name+": invalid manifest SHA-256.");
                if(hash!=declared)throw Fail("CFG-SQL-HASH",scriptDirectory+"/"+name+$": checksum mismatch. Expected {declared}; actual {hash}. Restore matching release SQL; do not rewrite applied checksums.");
                if(SqlScript.Split(text).Count==0)throw Fail("CFG-SQL-EMPTY",scriptDirectory+"/"+name+": no executable SQL statements.");
                migrations.Add(new(version,shortName,text,hash));
            }
            if(migrations.Count!=expected)throw Fail("CFG-SQL-COUNT",$"{role}: expected {expected} migrations, found {migrations.Count}.");
            return migrations.ToArray();
        }
    }
    internal void RequireCleanupScope(string config)
    {
        var defaults=Load(config,"ServerDefaults.json","SchemaVersion");
        var dev=O(defaults["Development"],"Development");
        static bool Yes(JsonNode? n)=>n is JsonValue v&&v.TryGetValue<bool>(out bool b)&&b;
        var gateway=O(defaults["GatewayServer"],"GatewayServer");
        var opts=O(gateway["Options"],"GatewayServer.Options");
        var features=O(gateway["Features"],"GatewayServer.Features");
        var account=O(defaults["AccountServer"],"AccountServer");
        if(!Yes(dev["EnableSplitAccountDatabase"])||!Yes(dev["EnableManagedDatabaseNames"])||
            !Yes(opts["RequireAccountAuth"])||Yes(opts["ProductionMode"])||
            !Yes(O(features["Session"],"GatewayServer.Features.Session")["SingleAccountSession"])||
            !Yes(O(features["Account"],"GatewayServer.Features.Account")["TicketOnly"])||
            S(account["TicketProvider"],"AccountServer.TicketProvider")!="Redis")
            throw Fail("CFG-CLEANUP-SCOPE","Cleanup needs CFG24 managed split topology, account authentication, Redis tickets and single session.");
        foreach(string k in new[]{"SchemaDir","PlayerJournalPath"})
            if(opts[k]!=null&&!string.IsNullOrEmpty(opts[k]!.GetValue<string>()))
                throw Fail("CFG-CLEANUP-SCOPE","GatewayServer.Options."+k+" must be empty.");
        var top=Load(config,"ServerTopology.json","SchemaVersion");
        if(Stores.Single(s=>s.Account).Database!="account")
            throw Fail("CFG-CLEANUP-SCOPE","Central account DB must be named account.");
        foreach(var item in A(top["Groups"],"Groups"))
        {
            var g=O(item,"Group");
            int gid=I(g["GroupId"],"GroupId");
            string reference=Id(S(g["GameDB"],"GameDB"),"GameDB");
            if(gid<=0||Stores.Single(s=>s.Ref==reference).Database!=FormattableString.Invariant($"game{gid:D2}"))
                throw Fail("CFG-CLEANUP-SCOPE","Each group requires its exact managed game DB name.");
        }
    }
    internal Migration[] For(Store s)=>s.Account?Account:Game;
}
