using System.Security.Cryptography;

// Cooperative lock shared with GameViewer. No concurrent external writers supported.
static class InstallTransaction
{
    static readonly string[] Roots = ["GameData", "Assets"];
    static void Check(bool ok, string message) { if (!ok) throw new IOException(message); }
    static void NoLink(string p) { Check((File.GetAttributes(p) & FileAttributes.ReparsePoint)==0,"Link: "+p); }
    static void Tree(string p) { NoLink(p); foreach(var f in Directory.EnumerateFileSystemEntries(p)) { NoLink(f); if(Directory.Exists(f)) Tree(f); } }
    static string Tx(string root) => Path.Combine(root,".patch-transaction");
    public static FileStream Acquire(string root)
    {
        root=Path.GetFullPath(root);
        for(string? p=root;p!=null;p=Path.GetDirectoryName(p)) NoLink(p);
        var path=Path.Combine(root,".patch.lock");
        if(File.Exists(path)) NoLink(path);
        return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    public static void CheckReady(string root)
    {
        Check(!Directory.Exists(Tx(root)) && !File.Exists(Tx(root)),"Pending transaction: run recover first");
        foreach(var n in Roots) Tree(Path.Combine(root,n));
    }
    static void Marker(string path,string value)
    {
        var temporary=path+".tmp";
        using (var f=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        { f.Write(System.Text.Encoding.ASCII.GetBytes(value)); f.Flush(true); }
        File.Move(temporary,path);
    }
    static void Verify(string root,(string Path,long Size,string Hash)[] entries)
    {
        var expected=entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        foreach(var n in Roots)
        {
            var dir=Path.Combine(root,n); Tree(dir);
            foreach(var f in Directory.EnumerateFiles(dir,"*",SearchOption.AllDirectories))
            {
                var rel=Path.GetRelativePath(root,f).Replace('\\','/');
                Check(expected.Remove(rel,out var e),"Unexpected file: "+rel);
                using var input=File.OpenRead(f);
                Check(input.Length==e.Size && Convert.ToHexString(SHA256.HashData(input)).Equals(e.Hash,StringComparison.OrdinalIgnoreCase),"Invalid file: "+rel);
            }
        }
        Check(expected.Count==0,"Missing files");
    }
    static void CopyTree(string src,string dst,CancellationToken ct)
    {
        NoLink(src); Directory.CreateDirectory(dst);
        foreach(var f in Directory.EnumerateFiles(src)) { ct.ThrowIfCancellationRequested(); NoLink(f); using var input=File.OpenRead(f); using var output=new FileStream(Path.Combine(dst,Path.GetFileName(f)),FileMode.CreateNew); input.CopyTo(output); output.Flush(true); }
        foreach(var d in Directory.EnumerateDirectories(src)) CopyTree(d,Path.Combine(dst,Path.GetFileName(d)),ct);
    }
    public static void CheckSpace(string path,long bytes)
    {
        // Advisory only: quotas, mount points and concurrent writers may change availability.
        var full=Path.GetFullPath(path);
        var drive=DriveInfo.GetDrives().Where(d=>full.StartsWith(Path.TrimEndingDirectorySeparator(d.RootDirectory.FullName)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) || full==d.RootDirectory.FullName).OrderByDescending(d=>d.RootDirectory.FullName.Length).FirstOrDefault()
            ?? new DriveInfo(Path.GetPathRoot(full)!);
        Check(drive.AvailableFreeSpace >= checked(bytes+64L*1024*1024),"Insufficient free space: "+path);
    }
    static bool ValidId(string s) => s.Length==64 && s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static string State(string root) => Path.Combine(root,".patch-release");
    static (long Sequence,string Id) ReadState(string path)
    {
        NoLink(path);
        Check(new FileInfo(path).Length <= 100,"Invalid release state size");
        var parts=File.ReadAllText(path).Split(':');
        Check(parts.Length==2,"Invalid release state");
        Check(long.TryParse(parts[0],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var seq) && seq>0 && ValidId(parts[1]),"Invalid release state");
        return (seq,parts[1]);
    }
    static string StateValue(long sequence,string id) => sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)+":"+id;
    public static void CheckSequence(string root,long sequence,string id)
    {
        Check(sequence>0 && ValidId(id),"Invalid release identity");
        var path=State(root);
        if(!File.Exists(path)) { Check(!Directory.Exists(path),"Invalid release state path"); return; }
        var current=ReadState(path);
        Check(sequence>current.Sequence || (sequence==current.Sequence && id==current.Id),"Release downgrade or sequence conflict");
    }
    public static bool IsCurrent(string root,long sequence,string id)
    {
        var path=State(root);
        return File.Exists(path) && ReadState(path)==(sequence,id);
    }
    static void PersistSequence(string root,long sequence,string id)
    {
        CheckSequence(root,sequence,id);
        var path=State(root);
        if(File.Exists(path) && ReadState(path)==(sequence,id)) return;
        var temporary=path+".tmp-"+Guid.NewGuid().ToString("N");
        using(var f=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        { f.Write(System.Text.Encoding.ASCII.GetBytes(StateValue(sequence,id))); f.Flush(true); }
        File.Move(temporary,path,true);
    }
    public static void Apply(string root,string stage,string rid,long sequence,(string Path,long Size,string Hash)[] entries,CancellationToken ct, Action<string>? checkpoint=null)
    {
        CheckReady(root); CheckSequence(root,sequence,rid); Verify(stage,entries); Check(ValidId(rid),"Invalid release ID");
        CheckSpace(root,entries.Sum(e=>e.Size));
        var tx=Tx(root); var next=Path.Combine(tx,"next"); var old=Path.Combine(tx,"old");
        Directory.CreateDirectory(tx);
        try
        {
            Directory.CreateDirectory(next); Directory.CreateDirectory(old);
            foreach(var n in Roots) CopyTree(Path.Combine(stage,n),Path.Combine(next,n),ct);
            Verify(next,entries); ct.ThrowIfCancellationRequested();
            Marker(Path.Combine(tx,"release-state"),StateValue(sequence,rid));
            Marker(Path.Combine(tx,"prepared"),rid); checkpoint?.Invoke("prepared");
            foreach(var n in Roots) { Directory.Move(Path.Combine(root,n),Path.Combine(old,n)); checkpoint?.Invoke("backup-"+n); Directory.Move(Path.Combine(next,n),Path.Combine(root,n)); checkpoint?.Invoke("install-"+n); }
            Verify(root,entries);
            Marker(Path.Combine(tx,"committed"),rid); checkpoint?.Invoke("committed");
        }
        catch { RecoverLocked(root); throw; }
        RecoverLocked(root);
        Console.WriteLine("Installed release: "+rid);
    }
    public static void Recover(string root) { root=Path.GetFullPath(root); using var gate=Acquire(root); RecoverLocked(root); }
    static void RecoverLocked(string root)
    {
        var tx=Tx(root); if(!Directory.Exists(tx)) { Check(!File.Exists(tx),"Invalid transaction path"); return; } Tree(tx);
        var old=Path.Combine(tx,"old"); var next=Path.Combine(tx,"next");
        // A commit marker is written only after both live trees verify. Keep it until cleanup completes.
        var commit=Path.Combine(tx,"committed"); var prepared=Path.Combine(tx,"prepared");
        bool committed=File.Exists(commit);
        if(committed)
        {
            var id=File.ReadAllText(commit);
            Check(ValidId(id) && File.Exists(prepared) && File.ReadAllText(prepared)==id,"Invalid commit marker; manual recovery required");
            foreach(var n in Roots) { Tree(Path.Combine(root,n)); Check(Directory.Exists(Path.Combine(old,n)) && !Directory.Exists(Path.Combine(next,n)),"Ambiguous committed state: "+n); }
            var state=ReadState(Path.Combine(tx,"release-state"));
            Check(state.Id==id,"Commit release state mismatch");
            PersistSequence(root,state.Sequence,state.Id);
        }
        if(!committed)
        {
            foreach(var n in Roots)
            {
                var backup=Path.Combine(old,n); var live=Path.Combine(root,n); var staged=Path.Combine(next,n);
                if(Directory.Exists(backup))
                {
                    if(Directory.Exists(live)) { Check(!Directory.Exists(staged),"Ambiguous recovery: "+n); Directory.Move(live,staged); }
                    Directory.Move(backup,live);
                }
                Check(Directory.Exists(live),"Missing live tree: "+n);
            }
        }
        // Rename completed transaction out of the blocking location before deleting its contents.
        var garbage=tx+".cleanup-"+Guid.NewGuid().ToString("N"); Directory.Move(tx,garbage);
        try { Directory.Delete(garbage,true); } catch(IOException) { Console.Error.WriteLine("Cleanup pending: "+garbage); } catch(UnauthorizedAccessException) { Console.Error.WriteLine("Cleanup pending: "+garbage); }
    }
}
