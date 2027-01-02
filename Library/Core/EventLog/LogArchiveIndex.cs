using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Core.EventLog.LogArchiveSearch;

namespace Core.EventLog;

// A bounded, conservative file-level index. False positives fall back to the verified scanner.
// No raw event JSON, IDs, amounts or previews are persisted. Cache is not an authentication boundary.
internal sealed class LogArchiveIndex
{
    internal const int Version=1, FieldBytes=64*1024, Fields=7, Probes=5, MaxFilesPerScope=1000;
    private const int HeaderBytes=4+4+32+32+8+8+8, BodyBytes=HeaderBytes+FieldBytes*Fields, FileBytes=BodyBytes+32;
    private const uint Magic=0x58494C45; // ELIX, little endian
    private readonly byte[] bits=new byte[FieldBytes*Fields];
    private long count,first=long.MaxValue,last=long.MinValue;
    private enum Field { Account,Character,Channel,Event,Transaction,Correlation,Category }
    internal static string? DefaultRoot()
    {
        string profile=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(profile)||!Path.IsPathFullyQualified(profile)?null:
            Path.Combine(profile,"MMORPGGame","ArchiveIndex","v1");
    }
    // SHA-256 per binary key, double hashing into a power-of-two bitset. Never use randomized GetHashCode.
    private bool Probe(Field field,ReadOnlySpan<byte> data,bool insert)
    {
        Span<byte> hash=stackalloc byte[32];SHA256.HashData(data,hash);
        uint a=BinaryPrimitives.ReadUInt32LittleEndian(hash),step=BinaryPrimitives.ReadUInt32LittleEndian(hash[4..])|1u;
        for(int i=0;i<Probes;i++)
        {
            uint bit=unchecked(a+(uint)i*step)&(FieldBytes*8u-1u);
            int offset=(int)field*FieldBytes+(int)(bit>>3);
            byte mask=(byte)(1<<(int)(bit&7));
            if(insert)bits[offset]|=mask;
            else if((bits[offset]&mask)==0)return false;
        }
        return true;
    }
    private bool Number(Field field,long value,bool insert)
    {Span<byte> data=stackalloc byte[8];BinaryPrimitives.WriteInt64LittleEndian(data,value);return Probe(field,data,insert);}
    private bool Id(Field field,Guid value,bool insert)
    {Span<byte> data=stackalloc byte[16];value.TryWriteBytes(data);return Probe(field,data,insert);}
    internal void Observe(EventEnvelope envelope)
    {
        var e=envelope.Event;long ticks=e.TimestampUtc.UtcDateTime.Ticks;count=checked(count+1);
        first=Math.Min(first,ticks);last=Math.Max(last,ticks);
        if(e.AccountId is long a)Number(Field.Account,a,true);
        if(e.CharacterId is long c)Number(Field.Character,c,true);
        Number(Field.Channel,envelope.Source.ChannelId,true);Number(Field.Category,(long)e.Category,true);
        Id(Field.Event,e.EventId,true);
        if(EventTransaction(e) is Guid tx)Id(Field.Transaction,tx,true);
        if(e.CorrelationId is Guid corr)Id(Field.Correlation,corr,true);
    }
    internal bool MayMatch(Filter f)
    {
        // AND of necessary conditions only. Keyword is intentionally not indexed.
        return count!=0&&last>=f.FromUtc.Ticks&&first<f.ToUtc.Ticks&&
            (f.Account==null||Number(Field.Account,f.Account.Value,false))&&
            (f.Character==null||Number(Field.Character,f.Character.Value,false))&&
            (f.Channel==null||Number(Field.Channel,f.Channel.Value,false))&&
            (f.Category==null||Number(Field.Category,(long)f.Category.Value,false))&&
            (f.EventId==null||Id(Field.Event,f.EventId.Value,false))&&
            (f.Transaction==null||Id(Field.Transaction,f.Transaction.Value,false))&&
            (f.Correlation==null||Id(Field.Correlation,f.Correlation.Value,false));
    }
    private static byte[] ManifestKey(Manifest m)=>SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(m));
    private static byte[] PathKey(string directory)=>SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))));
    private static bool Within(string parent,string child)
    {
        string relative=Path.GetRelativePath(parent,child);
        return !Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
    private static void PlainAncestors(string path)
    {
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
        {
            FileAttributes attributes;
            try{attributes=File.GetAttributes(d.FullName);}
            catch(FileNotFoundException){continue;}
            catch(DirectoryNotFoundException){continue;}
            if((attributes&FileAttributes.ReparsePoint)!=0||(attributes&FileAttributes.Directory)==0||d.LinkTarget!=null)
                throw new IOException("Linked cache directory.");
        }
    }
    private static string CachePath(string cacheRoot,string archiveRoot,string directory,Manifest m)
    {
        cacheRoot=Path.GetFullPath(cacheRoot);archiveRoot=Path.GetFullPath(archiveRoot);
        if(Within(archiveRoot,cacheRoot)||Within(cacheRoot,archiveRoot))
            throw new IOException("Index cache must be separate from archive root.");
        // Database is validated by ReadManifestAsync. Paths use only validated scope and hex names.
        if(m.GroupId<0||string.IsNullOrEmpty(m.Database)||m.Database.Length>64||
            m.Database.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c=='_')))throw new InvalidDataException("Invalid cache scope.");
        string scope=m.GroupId==0?"Global":FormattableString.Invariant($"Group{m.GroupId:D2}");
        string dir=Path.Combine(cacheRoot,scope,m.Database);PlainAncestors(dir);
        return Path.Combine(dir,Convert.ToHexString(PathKey(directory))+".idx");
    }
    private static void PlainFile(string path)
    {
        FileAttributes attributes;
        try{attributes=File.GetAttributes(path);}
        catch(FileNotFoundException){return;}
        catch(DirectoryNotFoundException){return;}
        if((attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0||new FileInfo(path).LinkTarget!=null)
            throw new IOException("Linked index.");
    }
    private static bool CacheError(Exception e)=>e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;
    private void CheckCount(Manifest m)
    {
        if(count!=m.Files[0].Rows||count<0||(count==0?(first!=long.MaxValue||last!=long.MinValue):
            (first<0||last> DateTime.MaxValue.Ticks||last<first)))throw new InvalidDataException("Index coverage mismatch.");
    }
    internal static LogArchiveIndex? TryLoad(string cacheRoot,string archiveRoot,string directory,Manifest m,out bool invalid)
    {
        invalid=false;
        try
        {
            string path=CachePath(cacheRoot,archiveRoot,directory,m);PlainFile(path);
            if(!File.Exists(path))return null;
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length!=FileBytes)throw new InvalidDataException("Index length.");
            byte[] data=new byte[FileBytes];stream.ReadExactly(data);
            if(stream.ReadByte()!=-1||!CryptographicOperations.FixedTimeEquals(SHA256.HashData(data.AsSpan(0,BodyBytes)),data.AsSpan(BodyBytes,32)))
                throw new InvalidDataException("Index hash.");
            using var reader=new BinaryReader(new MemoryStream(data,0,BodyBytes,false));
            if(reader.ReadUInt32()!=Magic||reader.ReadInt32()!=Version||
               !CryptographicOperations.FixedTimeEquals(reader.ReadBytes(32),ManifestKey(m))||
               !CryptographicOperations.FixedTimeEquals(reader.ReadBytes(32),PathKey(directory)))
                throw new InvalidDataException("Index identity or revision.");
            var index=new LogArchiveIndex{count=reader.ReadInt64(),first=reader.ReadInt64(),last=reader.ReadInt64()};
            index.CheckCount(m);reader.BaseStream.ReadExactly(index.bits);
            return index;
        }
        catch(Exception e) when(CacheError(e)){invalid=true;return null;}
    }
    internal bool TrySave(string cacheRoot,string archiveRoot,string directory,Manifest m,CancellationToken ct)
    {
        string? temp=null;
        try
        {
            ct.ThrowIfCancellationRequested();CheckCount(m);
            string path=CachePath(cacheRoot,archiveRoot,directory,m);
            string dir=Path.GetDirectoryName(path)!;Directory.CreateDirectory(dir);PlainAncestors(dir);PlainFile(path);
            if(!File.Exists(path)&&Directory.EnumerateFiles(dir,"*.idx",SearchOption.TopDirectoryOnly).Take(MaxFilesPerScope).Count()>=MaxFilesPerScope)
                return false;
            using var buffer=new MemoryStream(FileBytes);
            using(var w=new BinaryWriter(buffer,Encoding.UTF8,true))
            {
                w.Write(Magic);w.Write(Version);w.Write(ManifestKey(m));w.Write(PathKey(directory));
                w.Write(count);w.Write(first);w.Write(last);w.Write(bits);
            }
            byte[] body=buffer.ToArray();if(body.Length!=BodyBytes)throw new InvalidDataException("Index encoding.");
            string candidate=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
            using(var stream=new FileStream(candidate,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                temp=candidate;stream.Write(body);stream.Write(SHA256.HashData(body));stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();PlainAncestors(dir);PlainFile(path);
            File.Move(temp,path,true);temp=null;return true;
        }
        catch(Exception e) when(CacheError(e)){return false;}
        finally{if(temp!=null)try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
}
