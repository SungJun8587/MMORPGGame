using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;
using Target=LogDbOperations.Target;

internal static class LogDbBackup
{
    internal sealed record Manifest(int Version,int Group,string Database,string Host,uint Port,DateTimeOffset CreatedUtc,long Bytes,string Sha256);
    private static void PlainPath(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if(!d.Exists||d.LinkTarget!=null||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Missing or linked backup directory.");
    }
    private static FileStream OpenPlain(string path)
    {
        var f=new FileInfo(path);
        if(!f.Exists||f.LinkTarget!=null||(f.Attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("Missing or linked backup file.");
        return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    }
    private static ProcessStartInfo Client(Target t,string program)
    {
        var c=LogDbOperations.Dba(t);
        var p=new ProcessStartInfo(program){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        string ssl=c.SslMode switch {MySqlSslMode.None=>"DISABLED",MySqlSslMode.Preferred=>"PREFERRED",MySqlSslMode.Required=>"REQUIRED",MySqlSslMode.VerifyCA=>"VERIFY_CA",MySqlSslMode.VerifyFull=>"VERIFY_IDENTITY",_=>throw new InvalidOperationException("TLS mode unsupported.")};
        foreach(var arg in new[]{"--no-defaults","--protocol=TCP","--host="+t.Host,"--port="+t.Port,"--user="+c.UserID,"--ssl-mode="+ssl})p.ArgumentList.Add(arg);
        if(!string.IsNullOrWhiteSpace(c.SslCa))p.ArgumentList.Add("--ssl-ca="+c.SslCa);
        p.Environment["MYSQL_PWD"]=c.Password;
        return p;
    }
    private static async Task Run(ProcessStartInfo info,Stream? input,Stream output,CancellationToken ct)
    {
        using var p=Process.Start(info)??throw new IOException("MySQL client unavailable.");
        using var registration=ct.Register(()=>{try{if(!p.HasExited)p.Kill(true);}catch{}});
        var stderr=p.StandardError.BaseStream.CopyToAsync(Stream.Null,ct);
        var stdout=p.StandardOutput.BaseStream.CopyToAsync(output,ct);
        try
        {
            if(input!=null)await input.CopyToAsync(p.StandardInput.BaseStream,ct);
            p.StandardInput.Close();await Task.WhenAll(stderr,stdout,p.WaitForExitAsync(ct));
        }
        catch{try{if(!p.HasExited)p.Kill(true);}catch{}throw;}
        if(p.ExitCode!=0)throw new IOException("MySQL client failed.");
    }
    internal static async Task Lock(MySqlConnection db,Target t,CancellationToken ct)
    {
        using var c=new MySqlCommand("SELECT GET_LOCK(@key,0)",db);
        c.Parameters.AddWithValue("@key","MMOLog:"+Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(t.Database.ToUpperInvariant())))[..48]);
        if(Convert.ToInt64(await c.ExecuteScalarAsync(ct))!=1)throw new InvalidOperationException("Database maintenance lock unavailable.");
    }
    private static async Task<long> Number(MySqlConnection db,string sql,CancellationToken ct){using var c=new MySqlCommand(sql,db);return Convert.ToInt64(await c.ExecuteScalarAsync(ct));}
    private const string Objects="SELECT (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA=DATABASE())";
    internal static async Task<string> Create(Target t,string root,CancellationToken ct)
    {
        root=Path.GetFullPath(root);Directory.CreateDirectory(root);PlainPath(root);
        await using var db=await LogDbOperations.OpenDba(t,ct,true);await Lock(db,t,ct);await LogDbOperations.VerifyScope(db,t,ct);
        // All expected LogDB tables are InnoDB. Do not silently omit views/routines/triggers/events.
        var allowed=new HashSet<string>(new[]{"log_scope","log_events","log_file_checkpoints"},StringComparer.Ordinal);
        if(t.Group>0){allowed.UnionWith(new[]{"log_schema_features","log_save_reason_evidence"});allowed.UnionWith(Game.LogServer.LogDbPartitionPlan.Tables.Select(x=>x.Table));allowed.UnionWith(Game.LogServer.LogDbPartitionPlan.AuxiliaryTables);}
        allowed.UnionWith(Game.LogServer.NumericLogProjection.Tables(t.Group));
        int count=0;
        using(var cmd=new MySqlCommand("SELECT TABLE_NAME,TABLE_TYPE,ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE()",db))
        using(var r=await cmd.ExecuteReaderAsync(ct))
        {while(await r.ReadAsync(ct)){if(!allowed.Contains(r.GetString(0))||r.GetString(1)!="BASE TABLE"||r.IsDBNull(2)||!r.GetString(2).Equals("InnoDB",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unexpected backup object.");count++;}}
        if(await Number(db,Objects,ct)!=count)throw new InvalidDataException("Unexpected DB routines/triggers/events.");
        string dir=Path.Combine(root,t.Scope+"_"+DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);PlainPath(dir);
        string file=Path.Combine(dir,"database.sql");
        var p=Client(t,"mysqldump");
        foreach(string arg in new[]{"--single-transaction","--quick","--skip-lock-tables","--no-tablespaces","--set-gtid-purged=OFF","--skip-add-drop-table","--skip-triggers","--hex-blob",t.Database})p.ArgumentList.Add(arg);
        try
        {
            await using(var outFile=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)){await Run(p,null,outFile,ct);outFile.Flush(true);}
            await using var input=OpenPlain(file);
            if(input.Length==0)throw new InvalidDataException("Empty dump.");
            var manifest=new Manifest(1,t.Group,t.Database,t.Host,t.Port,DateTimeOffset.UtcNow,input.Length,Convert.ToHexString(await SHA256.HashDataAsync(input,ct)));
            File.WriteAllText(Path.Combine(dir,"manifest.pending"),JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}));
            File.Move(Path.Combine(dir,"manifest.pending"),Path.Combine(dir,"manifest.json"));
            Console.WriteLine("Backup completed: "+dir);
            await Verify(t,dir,ct);return dir;
        }
        catch{Console.Error.WriteLine("Incomplete backup. Manifest absent; never restore.");throw;}
    }
    private static Manifest ReadManifest(Target t,string dir,FileStream input)
    {
        using var meta=OpenPlain(Path.Combine(dir,"manifest.json"));
        if(meta.Length>16384)throw new InvalidDataException("Manifest too large.");
        var m=JsonSerializer.Deserialize<Manifest>(meta)??throw new InvalidDataException("Manifest missing.");
        if(m.Version!=1||m.Group!=t.Group||m.Database!=t.Database||!string.Equals(m.Host,t.Host,StringComparison.OrdinalIgnoreCase)||m.Port!=t.Port||m.Bytes<=0||m.Bytes!=input.Length||m.Sha256.Length!=64)throw new InvalidDataException("Backup identity/length/hash mismatch.");
        return m;
    }
    private static async Task<Manifest> Validate(Target t,string dir,FileStream input,CancellationToken ct)
    {
        var m=ReadManifest(t,dir,input);
        if(!string.Equals(m.Sha256,Convert.ToHexString(await SHA256.HashDataAsync(input,ct)),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup SHA256 mismatch.");
        input.Position=0;return m;
    }
    internal static async Task Verify(Target t,string dir,CancellationToken ct)
    {dir=Path.GetFullPath(dir);PlainPath(dir);await using var input=OpenPlain(Path.Combine(dir,"database.sql"));var m=await Validate(t,dir,input,ct);Console.WriteLine($"Verified {t.Scope}, UTC {m.CreatedUtc:O}, {m.Bytes} bytes.");}
    internal static void History(Target t,string root)
    {
        root=Path.GetFullPath(root);if(!Directory.Exists(root)){Console.WriteLine("No backups.");return;}PlainPath(root);
        foreach(var dir in new DirectoryInfo(root).EnumerateDirectories(t.Scope+"_*").OrderByDescending(x=>x.LastWriteTimeUtc).Take(200))
        {try{PlainPath(dir.FullName);using var f=OpenPlain(Path.Combine(dir.FullName,"database.sql"));var m=ReadManifest(t,dir.FullName,f);Console.WriteLine($"{m.CreatedUtc:O} {m.Bytes} bytes | hash not checked | {dir.FullName}");}catch{Console.WriteLine("Unverified/incomplete: "+dir.Name);}}
    }
    internal static async Task Restore(Target t,string dir,CancellationToken ct)
    {
        dir=Path.GetFullPath(dir);PlainPath(dir);
        // Hold the same validated SQL file handle for import.
        await using var sql=OpenPlain(Path.Combine(dir,"database.sql"));await Validate(t,dir,sql,ct);
        await using var db=await LogDbOperations.OpenDba(t,ct,false);await Lock(db,t,ct);
        if(await Number(db,Objects,ct)!=0)throw new InvalidOperationException("Restore requires an existing EMPTY LogDB. Never overwrite.");
        var p=Client(t,"mysql");p.ArgumentList.Add("--binary-mode");p.ArgumentList.Add("--local-infile=0");p.ArgumentList.Add("--database="+t.Database);
        await Run(p,sql,Stream.Null,ct);await LogDbOperations.VerifyScope(db,t,ct);
        Console.WriteLine("Import and scope check complete. Run status and numeric reconciliation before restarting. Failed imports require manual review.");
    }
}
