using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Core.EventLog;

namespace Game.LogServer;

internal static class ArchiveSafety
{
    internal const int Version=1;
    internal sealed record Column(string Name,string Type);
    internal sealed record DataFile(string Name,long Rows,long PlainBytes,string PlainHash,long CompressedBytes,string CompressedHash,Column[] Columns);
    internal sealed record Manifest(int Version,string Kind,int GroupId,string Database,DateTimeOffset CreatedUtc,
        string? Table,string? Partition,DateOnly? From,DateOnly? To,string? RelativePath,string? FileId,DataFile[] Files);

    internal static void RequireDirectory(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0||d.LinkTarget!=null)
                throw new IOException("Archive directory absent or linked.");
    }
    internal static void RequirePlainFile(string path)
    {
        var file=new FileInfo(path);
        if(!file.Exists||file.LinkTarget!=null||(file.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Archive file absent or linked.");
        RequireDirectory(file.DirectoryName!);
    }
    internal static void RequireAbsent(string path)
    {
        // GetAttributes reports an existing reparse entry even when its target is absent.
        // CreateNew / non-overwriting Move are still used for the final operation.
        try { _=File.GetAttributes(path); }
        catch(FileNotFoundException){return;}
        catch(DirectoryNotFoundException){return;}
        throw new IOException("Destination already exists or linked.");
    }
    internal static bool Inside(string root,string path)
    {
        string relative=Path.GetRelativePath(Path.GetFullPath(root),Path.GetFullPath(path));
        return relative=="."||(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal));
    }
    internal static string Outside(string root,string path)
    {
        string full=Path.GetFullPath(path);
        if(Inside(root,full)||Inside(full,root))throw new IOException("Archive and audit roots must be disjoint.");
        return full;
    }
    internal static string NewDirectory(string root,string path)
    {
        string full=Outside(root,path);RequireDirectory(Path.GetDirectoryName(full)!);RequireAbsent(full);
        Directory.CreateDirectory(full);RequireDirectory(full);return full;
    }
    internal static string SafeJoin(string root,string relative)
    {
        if(string.IsNullOrWhiteSpace(relative)||relative.Contains('\\')||relative.Contains(':')||relative.StartsWith('/')||
            relative.Split('/').Any(p=>p.Length==0||p=="."||p==".."||p.EndsWith('.')||p.EndsWith(' ')||p.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new InvalidDataException("Invalid relative archive path.");
        string full=Path.GetFullPath(Path.Combine(root,relative.Replace('/',Path.DirectorySeparatorChar)));
        if(!Inside(root,full))throw new InvalidDataException("Archive path escaped root.");
        return full;
    }
    internal static string CreateParents(string root,string relative)
    {
        RequireDirectory(root);
        string full=SafeJoin(root,relative);
        string parent=root;
        foreach(string part in relative.Split('/').SkipLast(1))
        {
            parent=Path.Combine(parent,part);
            if(!Directory.Exists(parent)){RequireAbsent(parent);Directory.CreateDirectory(parent);}
            RequireDirectory(parent);
        }
        return full;
    }
    internal static string Hex(byte[] b)=>Convert.ToHexString(b);
    internal static async Task<string> HashFileAsync(string path,CancellationToken ct)
    {
        RequirePlainFile(path);
        await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        return Hex(await SHA256.HashDataAsync(file,ct));
    }
    internal static async Task<DataFile> DescribeAsync(string dir,string name,long rows,long plainBytes,string hash,Column[] columns,CancellationToken ct)
    {
        string path=SafeJoin(dir,name);
        return new(name,rows,plainBytes,hash,new FileInfo(path).Length,await HashFileAsync(path,ct),columns);
    }
    internal static async Task VerifyDataAsync(string dir,DataFile file,bool jsonRows,CancellationToken ct)
    {
        string path=SafeJoin(dir,file.Name);RequirePlainFile(path);
        if(file.Rows<0||file.PlainBytes<0||file.CompressedBytes<=0||
            new FileInfo(path).Length!=file.CompressedBytes||await HashFileAsync(path,ct)!=file.CompressedHash)
            throw new InvalidDataException("Compressed archive checksum mismatch.");
        await using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        await using var gzip=new GZipStream(source,CompressionMode.Decompress);
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[65536];long length=0,lines=0;int n;byte last=0;
        while((n=await gzip.ReadAsync(buffer,ct))>0)
        {
            ct.ThrowIfCancellationRequested();length=checked(length+n);
            if(length>file.PlainBytes)throw new InvalidDataException("Archive exceeds expected plain length.");
            sha.AppendData(buffer,0,n);
            for(int i=0;i<n;i++)if(buffer[i]==10)lines++;
            last=buffer[n-1];
        }
        if(length!=file.PlainBytes||Hex(sha.GetHashAndReset())!=file.PlainHash||
            (jsonRows&&(lines!=file.Rows||(length>0&&last!=10))))
            throw new InvalidDataException("Archive round-trip checksum or row count mismatch.");
    }
    internal static async Task WriteManifestAsync(string dir,Manifest manifest,CancellationToken ct)
    {
        // A missing manifest means incomplete archive. Do not publish it until every data file verifies.
        foreach(var f in manifest.Files)await VerifyDataAsync(dir,f,manifest.Kind=="DbPartition",ct);
        string path=Path.Combine(dir,"archive.json"),temp=Path.Combine(dir,"archive."+Guid.NewGuid().ToString("N")+".tmp");
        RequireAbsent(path);
        bool created=false;
        try
        {
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;await JsonSerializer.SerializeAsync(output,manifest,new JsonSerializerOptions{WriteIndented=true},ct);output.Flush(true);}
            File.Move(temp,path,false);created=false;
        }
        finally{if(created)try{File.Delete(temp);}catch{}}
    }
    internal static async Task<Manifest> ReadVerifiedAsync(string dir,CancellationToken ct)
    {
        dir=Path.GetFullPath(dir);RequireDirectory(dir);
        string path=Path.Combine(dir,"archive.json");RequirePlainFile(path);
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>1024*1024)throw new InvalidDataException("Manifest too large.");
        var m=await JsonSerializer.DeserializeAsync<Manifest>(stream,cancellationToken:ct)??throw new InvalidDataException("Missing manifest.");
        if(m.Version!=Version||m.GroupId<0||string.IsNullOrWhiteSpace(m.Database)||m.CreatedUtc.Offset!=TimeSpan.Zero||
            m.Files is null||m.Files.Any(f=>f is null||f.Columns is null||string.IsNullOrWhiteSpace(f.Name)||f.Name.Contains('/')||f.Name.Contains('\\')||
                f.Columns.Any(c=>c is null||string.IsNullOrWhiteSpace(c.Name)||string.IsNullOrWhiteSpace(c.Type))||f.Columns.Select(c=>c.Name).Distinct(StringComparer.Ordinal).Count()!=f.Columns.Length)||
            m.Files.Select(f=>f.Name).Distinct(StringComparer.Ordinal).Count()!=m.Files.Length)
            throw new InvalidDataException("Invalid archive manifest.");
        if(m.Kind=="AuditFile")
        {
            if(m.Files.Length!=1||m.Files[0].Name!="audit.jsonl.gz"||m.RelativePath is null||m.FileId is null||
                m.Files[0].PlainBytes<=0||m.Files[0].Rows<1||m.Files[0].Columns.Length!=0)
                throw new InvalidDataException("Invalid audit manifest.");
            if(m.FileId!=Hex(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(m.RelativePath))))throw new InvalidDataException("Invalid archive file identity.");
        }
        else if(m.Kind=="DbPartition")
        {
            if(m.GroupId<=0||m.Files.Length!=4||m.From is null||m.To is null||m.From>=m.To||
                !m.Files.Select(f=>f.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"canonical.jsonl.gz","receipt.jsonl.gz","legacy.jsonl.gz","numeric.jsonl.gz"})||
                m.Files.Select(f=>f.Rows).Distinct().Count()!=1||m.Files.Any(f=>f.Columns.Length==0))
                throw new InvalidDataException("Invalid partition manifest.");
        }
        else throw new InvalidDataException("Unknown archive kind.");
        foreach(var file in m.Files)await VerifyDataAsync(dir,file,m.Kind=="DbPartition",ct);
        return m;
    }
}
