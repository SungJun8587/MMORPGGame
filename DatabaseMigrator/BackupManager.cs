using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;

internal sealed record BackupManifest(string Store, string Host, uint Port, string Database, DateTimeOffset CreatedUtc, long Bytes, string Sha256);
internal static class BackupManager
{
    private static string Hash(string path) { using var stream=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static ProvisioningDiagnosticException Fail(string message)=>new("DB-BACKUP",message);
    internal static Store Select(Plan plan,string reference)=>plan.Stores.SingleOrDefault(s=>s.Ref.Equals(reference,StringComparison.OrdinalIgnoreCase))??throw Fail("Unknown store reference.");
    private static ProcessStartInfo Start(Store s,string executable)
    {
        var c=s.Connection(true,true);
        var p=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true,RedirectStandardInput=true,CreateNoWindow=true};
        foreach(var a in new[]{"--no-defaults","--protocol=TCP","--host="+s.Host,"--port="+s.Port,"--user="+c.UserID,"--ssl-mode=REQUIRED"})p.ArgumentList.Add(a);
        // Child-only credential; never put it in command arguments or logs.
        p.Environment["MYSQL_PWD"]=c.Password;
        return p;
    }
    private static async Task Run(ProcessStartInfo info,Stream? input,Stream output,CancellationToken ct)
    {
        using var p=Process.Start(info)??throw Fail("MySQL client could not start.");
        using var cancel=ct.Register(()=>{try{if(!p.HasExited)p.Kill(true);}catch{}});
        var err=p.StandardError.BaseStream.CopyToAsync(Stream.Null,ct);
        var read=p.StandardOutput.BaseStream.CopyToAsync(output,ct);
        try { if(input!=null)await input.CopyToAsync(p.StandardInput.BaseStream,ct); p.StandardInput.Close(); await Task.WhenAll(read,err,p.WaitForExitAsync(ct)); }
        catch { try{if(!p.HasExited)p.Kill(true);}catch{} throw; }
        if(p.ExitCode!=0)throw Fail("MySQL client failed; exit code "+p.ExitCode+". Inspect client installation and permissions. No automatic retry.");
    }
    internal static async Task<string> Create(Store s,string root,CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        string dir=Path.Combine(root,s.Ref+"_"+DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string sql=Path.Combine(dir,"database.sql");
        var p=Start(s,"mysqldump");
        foreach(var a in new[]{"--single-transaction","--quick","--skip-lock-tables","--no-tablespaces","--set-gtid-purged=OFF","--routines","--events","--triggers","--skip-add-drop-table","--hex-blob",s.Database})p.ArgumentList.Add(a);
        try {
            await using(var f=new FileStream(sql,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { await Run(p,null,f,ct); f.Flush(true); }
            long bytes=new FileInfo(sql).Length;if(bytes==0)throw Fail("Empty dump.");
            var manifest=new BackupManifest(s.Ref,s.Host,s.Port,s.Database,DateTimeOffset.UtcNow,bytes,Hash(sql));
            File.WriteAllText(Path.Combine(dir,"manifest.pending"),JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}));
            File.Move(Path.Combine(dir,"manifest.pending"),Path.Combine(dir,"manifest.json"));
            Console.WriteLine("[BACKUP OK] "+s.Ref+" | "+dir);
            Verify(dir); return dir;
        } catch { Console.Error.WriteLine("[BACKUP INCOMPLETE] "+s.Ref+"; do not restore this directory."); throw; }
    }
    internal static BackupManifest Verify(string dir)
    {
        var m=JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(dir,"manifest.json")))??throw Fail("Invalid manifest.");
        string sql=Path.Combine(dir,"database.sql");
        if(m.Bytes<=0||new FileInfo(sql).Length!=m.Bytes||!string.Equals(Hash(sql),m.Sha256,StringComparison.OrdinalIgnoreCase))throw Fail("Backup size or SHA256 mismatch.");
        Console.WriteLine("[BACKUP VERIFIED] "+m.Store+" | "+m.CreatedUtc.ToString("O")+" | bytes="+m.Bytes);
        return m;
    }
    internal static void History(string root)
    {
        if(!Directory.Exists(root))return;
        foreach(var dir in Directory.EnumerateDirectories(root).OrderBy(x=>x,StringComparer.Ordinal))
        { try{Verify(dir);}catch{Console.WriteLine("[BACKUP INVALID] "+Path.GetFileName(dir));} }
    }
    internal static async Task Restore(Store s,string dir,CancellationToken ct, Store? legacySource=null)
    {
        var m=Verify(dir);
        var expected=legacySource??s;
        if(m.Store!=expected.Ref||m.Host!=expected.Host||m.Port!=expected.Port||m.Database!=expected.Database||expected.Host!=s.Host||expected.Port!=s.Port)throw Fail("Backup target identity mismatch.");
        await using var c=new MySqlConnection(s.Connection(true,true).ConnectionString);await c.OpenAsync(ct);
        await using var cmd=c.CreateCommand();cmd.CommandText="SELECT (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA=DATABASE())+(SELECT COUNT(*) FROM information_schema.EVENTS WHERE EVENT_SCHEMA=DATABASE())";
        if(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))!=0)throw Fail("Restore requires an existing empty target database. No automatic DROP or overwrite.");
        var p=Start(s,"mysql");p.ArgumentList.Add("--binary-mode");p.ArgumentList.Add("--local-infile=0");p.ArgumentList.Add("--database="+s.Database);
        await using var f=File.OpenRead(Path.Combine(dir,"database.sql"));
        await Run(p,f,Stream.Null,ct);
        Console.WriteLine("[RESTORE IMPORTED] Run validate before starting servers. Failed imports require manual review.");
    }
}
