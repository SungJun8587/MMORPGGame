using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length == 2 && args[0] == "recover")
{
    try { InstallTransaction.Recover(args[1]); return 0; }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
}
bool apply = args.Length == 5 && args[4] == "--apply";
if (args.Length != 4 && !apply)
{
    Console.Error.WriteLine("Usage: GameViewer.Updater <url> <public.pem> <installed-root> <new-stage>");
    return 2;
}
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
// Launcher owns stdin; EOF is not a cancellation request.
if (Console.IsInputRedirected) _ = Task.Run(async () => {
    try { if (await Console.In.ReadLineAsync() == "CANCEL") cancel.Cancel(); }
    catch (ObjectDisposedException) { } catch (IOException) { }
});
try { await new Updater(args, cancel.Token, apply).Run(); return 0; }
catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Console.Error.WriteLine("Cancelled"); return 3; }
catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }

sealed class Updater(string[] args, CancellationToken ct, bool apply)
{
    static readonly Regex Hex = new("\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    static readonly Regex Segment = new("\\A[A-Za-z0-9_ .()-]+\\z", RegexOptions.CultureInvariant);
    readonly string installed = Path.GetFullPath(args[2]);
    readonly string stage = Path.GetFullPath(args[3]);
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }) { Timeout = TimeSpan.FromSeconds(30) };
    readonly object progressGate = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    long networkBytes;
    void Report(string phase, int done=0, int count=0, long verified=0, long total=0, long reused=0)
    {
        lock(progressGate) Console.WriteLine("PATCH_PROGRESS " + JsonSerializer.Serialize(new { phase, done, count, verified, total, reused, network = Interlocked.Read(ref networkBytes), seconds = clock.Elapsed.TotalSeconds }));
    }
    sealed record Entry(string Path, long Size, string Hash);
    static void Require(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
    static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static async Task<bool> Matches(string path, Entry e, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        using var f = File.OpenRead(path);
        return f.Length == e.Size && Convert.ToHexString(await SHA256.HashDataAsync(f, token)).Equals(e.Hash, StringComparison.OrdinalIgnoreCase);
    }
    static void NoLinks(string path)
    {
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
        {
            try { Require((File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0, "Reparse point: " + p); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
    }
    static bool Inside(string child, string parent) => child.Equals(parent, StringComparison.OrdinalIgnoreCase) || child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    static string Safe(string p)
    {
        var parts = p.Split('/');
        Require(parts.Length >= 2 && (parts[0] == "GameData" || parts[0] == "Assets"), "Invalid root: " + p);
        foreach (var s in parts)
        {
            Require(Segment.IsMatch(s) && !s.EndsWith('.') && !s.EndsWith(' ') && !Regex.IsMatch(s.Split('.')[0], "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase), "Unsafe path: " + p);
        }
        Require(parts[0] != "GameData" || p.EndsWith(".json", StringComparison.Ordinal), "Nonpublic data type");
        return p;
    }
    static void Unique(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object) { var keys = new HashSet<string>(); foreach (var p in e.EnumerateObject()) { Require(keys.Add(p.Name), "Duplicate JSON key"); Unique(p.Value); } }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var v in e.EnumerateArray()) Unique(v);
    }
    static string Str(JsonElement e, string key) => e.GetProperty(key).GetString() ?? throw new InvalidDataException(key);
    async Task<byte[]> Metadata(string url, int limit)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream(); var b = new byte[8192]; int n;
        while ((n = await input.ReadAsync(b.AsMemory(), timeout.Token)) != 0) { Require(output.Length + n <= limit, "Metadata too large"); output.Write(b, 0, n); }
        return output.ToArray();
    }
    public async Task Run()
    {
        using var client = http;
        var uri = new Uri(args[0]);
        Require((uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "", "HTTPS required except loopback");
        var url = uri.AbsoluteUri.TrimEnd('/');
        NoLinks(installed); NoLinks(stage); NoLinks(args[1]);
        Require(!Inside(stage, installed) && !Inside(installed, stage) && !Directory.Exists(stage) && !File.Exists(stage), "Stage must be a new separate directory");
        Require(Directory.Exists(Path.GetDirectoryName(stage)), "Stage parent must exist");
        Report("metadata");
        var rid = Encoding.ASCII.GetString(await Metadata(url + "/v1/current", 64)); Require(Hex.IsMatch(rid), "Invalid release ID");
        var raw = await Metadata(url + "/v1/releases/" + rid + "/release.json", 16*1024*1024);
        var sig = await Metadata(url + "/v1/releases/" + rid + "/release.sig", 16384);
        Require(Hash(raw) == rid, "Release ID mismatch");
        using var rsa = RSA.Create(); rsa.ImportFromPem(await File.ReadAllTextAsync(args[1], ct));
        Require(rsa.KeySize >= 2048 && rsa.VerifyData(raw, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "Invalid release signature");
        using var doc = JsonDocument.Parse(raw); var m = doc.RootElement; Unique(m);
        Require(m.GetProperty("schemaVersion").GetInt32() == 2 && Hex.IsMatch(Str(m,"dataVersion")) && Hex.IsMatch(Str(m,"assetVersion")), "Invalid release schema");
        var sequence = m.GetProperty("releaseSequence").GetInt64();
        Require(sequence > 0, "Invalid release sequence");
        var entries = m.GetProperty("files").EnumerateArray().Select(e => new Entry(Safe(Str(e,"path")), e.GetProperty("size").GetInt64(), Str(e,"sha256"))).ToArray();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var dirs = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            Require(e.Size >= 0 && e.Size <= 8L*1024*1024*1024 && Hex.IsMatch(e.Hash) && paths.Add(e.Path), "Invalid file entry");
            var parts = e.Path.Split('/'); for (int i=1;i<parts.Length;i++) { var d=string.Join("/",parts.Take(i)); Require(!dirs.TryGetValue(d,out var old)||old==d,"Directory case collision"); dirs[d]=d; }
        }
        Require(entries.Length <= 100000 && entries.Sum(e=>e.Size) <= 64L*1024*1024*1024, "Release too large");
        Require(!paths.Overlaps(dirs.Keys) && paths.Contains("GameData/Manifest.json") && paths.Contains("Assets/AssetManifest.json"), "Invalid inventory");
        using var installLock = apply ? InstallTransaction.Acquire(installed) : null;
        if (apply) { InstallTransaction.CheckReady(installed); InstallTransaction.CheckSequence(installed, sequence, rid); }
        long releaseBytes = entries.Sum(e=>e.Size);
        if (apply && InstallTransaction.IsCurrent(installed, sequence, rid))
        {
            Report("check", count:entries.Length,total:releaseBytes);
            if (await ExactInstalled(entries))
            {
                ct.ThrowIfCancellationRequested();
                Report("complete",entries.Length,entries.Length,releaseBytes,releaseBytes,releaseBytes);
                Console.WriteLine("Already current; no installation required."); return;
            }
        }
        InstallTransaction.CheckSpace(Path.GetDirectoryName(stage)!, releaseBytes);
        var work = stage + ".work-" + Guid.NewGuid().ToString("N"); Directory.CreateDirectory(work);
        long downloaded=0, reused=0; int done=0;
        long total=entries.Sum(e=>e.Size);
        Report("transfer", count:entries.Length,total:total);
        using var tickerStop = new CancellationTokenSource();
        var ticker = Task.Run(async () => {
            try { while(true) { await Task.Delay(500,tickerStop.Token); lock(progressGate) Report("transfer",done,entries.Length,downloaded+reused,total,reused); } }
            catch(OperationCanceledException) when(tickerStop.IsCancellationRequested) {}
        });
        try
        {
            await Parallel.ForEachAsync(entries, new ParallelOptions { MaxDegreeOfParallelism=4, CancellationToken=ct }, async (e, token) =>
            {
                var target=Path.Combine(work,e.Path); var source=Path.Combine(installed,e.Path); NoLinks(source); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (await Matches(source,e,token)) { File.Copy(source,target); Require(await Matches(target,e,token),"Source changed"); lock(progressGate) { reused+=e.Size; done++; } }
                else { await Fetch(url,e,target,token); lock(progressGate) { downloaded+=e.Size; done++; } }
                lock(progressGate) Report("transfer",done,entries.Length,downloaded+reused,total,reused);
            });
            tickerStop.Cancel(); await ticker;
            Report("verify",done,entries.Length,total,total,reused);
            foreach (var (prefix,name,versionKey,scope) in new[]{("GameData","Manifest.json","dataVersion","client"),("Assets","AssetManifest.json","assetVersion","assets")})
            {
                using var sub=JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(work,prefix,name),ct)); var s=sub.RootElement; Unique(s);
                Require(s.GetProperty("schemaVersion").GetInt32()==1 && Str(s,"scope")==scope && Str(s,versionKey)==Str(m,versionKey),"Nested manifest mismatch");
                var expected=entries.Where(e=>e.Path.StartsWith(prefix+"/",StringComparison.Ordinal)&&e.Path!=prefix+"/"+name).ToDictionary(e=>e.Path,StringComparer.Ordinal);
                foreach(var f in s.GetProperty("files").EnumerateArray()) { var p=prefix+"/"+Str(f,"path"); Require(expected.Remove(p,out var e)&&e.Size==f.GetProperty("size").GetInt64()&&e.Hash==Str(f,"sha256"),"Nested inventory mismatch"); }
                Require(expected.Count==0,"Missing nested entries");
            }
            ct.ThrowIfCancellationRequested(); Directory.Move(work,stage); Console.WriteLine("Verified stage: "+stage+" release="+rid);
            if (apply) { Report("install",done,entries.Length,total,total,reused); InstallTransaction.Apply(installed, stage, rid, sequence, entries.Select(e => (e.Path,e.Size,e.Hash)).ToArray(), ct);
                try { Directory.Delete(stage,true); } catch(IOException) { Console.Error.WriteLine("Stage cleanup pending: "+stage); } catch(UnauthorizedAccessException) { Console.Error.WriteLine("Stage cleanup pending: "+stage); }
            }
            Report("complete",done,entries.Length,total,total,reused);
        }
        finally { tickerStop.Cancel(); await ticker; if (Directory.Exists(work)) Directory.Delete(work,true); }
    }
    async Task<bool> ExactInstalled(Entry[] entries)
    {
        var expected = entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        foreach (var prefix in new[]{"GameData","Assets"})
        foreach (var file in Directory.EnumerateFiles(Path.Combine(installed,prefix),"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested(); NoLinks(file);
            var relative=Path.GetRelativePath(installed,file).Replace('\\','/');
            if (!expected.Remove(relative,out var entry) || !await Matches(file,entry,ct)) return false;
        }
        return expected.Count==0;
    }
    async Task Fetch(string url, Entry e, string target, CancellationToken token)
    {
        for(int attempt=0;attempt<3;attempt++)
        {
            try
            {
                long offset=File.Exists(target)?new FileInfo(target).Length:0;
                if(offset==e.Size && await Matches(target,e,token)) return;
                if(offset>=e.Size) { File.Delete(target); offset=0; }
                using var req=new HttpRequestMessage(HttpMethod.Get,url+"/v1/blobs/"+e.Hash);
                if(offset>0) req.Headers.Range=new RangeHeaderValue(offset,null);
                using var response=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token);
                if(response.StatusCode==HttpStatusCode.OK) offset=0;
                else { var range=response.Content.Headers.ContentRange; Require(offset>0 && response.StatusCode==HttpStatusCode.PartialContent && range?.Unit=="bytes" && range.From==offset && range.To==e.Size-1 && range.Length==e.Size,"Invalid range response"); }
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromMinutes(5));
                await using(var input=await response.Content.ReadAsStreamAsync(deadline.Token))
                await using(var output=new FileStream(target,offset==0?FileMode.Create:FileMode.Append,FileAccess.Write,FileShare.None,65536,true))
                { var b=new byte[65536]; long remaining=e.Size-offset; int n; while((n=await input.ReadAsync(b.AsMemory(),deadline.Token))!=0) { Interlocked.Add(ref networkBytes,n); Require(n<=remaining,"Oversized blob"); await output.WriteAsync(b.AsMemory(0,n),deadline.Token); remaining-=n; } Require(remaining==0,"Truncated blob"); }
                if(await Matches(target,e,token)) return;
                File.Delete(target); throw new IOException("Blob hash mismatch");
            }
            catch(Exception ex) when(attempt<2 && !token.IsCancellationRequested && (ex is IOException or HttpRequestException or OperationCanceledException)) { await Task.Delay(TimeSpan.FromSeconds(attempt+1),token); }
        }
        throw new IOException("Download failed: "+e.Path);
    }
}
