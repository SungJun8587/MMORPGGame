using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Bounded static resource index. A missing literal or zero references is not a deletion decision.</summary>
internal static class ResourceIntegrityService
{
    internal sealed record Finding(string State, string Path, string Detail);
    internal sealed record Report(Finding[] Findings, int Resources, int Documents, int Skipped, bool Limited);
    private sealed record Scope(string Name, string Root);
    private sealed class Asset
    {
        internal string Path = "", Name = "";
        internal long Bytes;
        internal int Exact, Candidate;
        internal readonly List<string> Evidence = new();
    }
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> AssetExt = new(new[] { ".png",".jpg",".jpeg",".webp",".bmp",".dds",".tga",".ktx",".ktx2",
        ".glb",".gltf",".fbx",".obj",".mtl",".dae",".cm",".wav",".ogg",".mp3",".flac",".ttf",".otf",".vert",".frag",".glsl",".shader",".bin",".atlas" }, Cmp);
    private static readonly HashSet<string> SkipDirs = new(new[] { "bin","obj",".git",".vs","node_modules","__pycache__","Deployment","Packages" }, Cmp);
    // Quoted static resource literals, never arbitrary log lines or credential values.
    private static readonly Regex Literal = new("[\"'](?<p>[A-Za-z0-9_./\\\\ -]{1,240}\\.[A-Za-z0-9]{2,8})[\"']", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const int MaxNodes = 100000, MaxDocuments = 5000, MaxFindings = 30000, MaxReferences = 150000;
    private const long MaxDocumentBytes = 4 * 1024 * 1024, MaxTotalDocumentBytes = 128 * 1024 * 1024;
    private static string Normalize(string s) => s.Replace('\\', '/').Trim();
    private static bool IsAsset(string path) => AssetExt.Contains(Path.GetExtension(path));
    private static bool SafeRelative(string path) => !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) &&
        !path.Contains(':') && !path.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
    private static bool Link(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static bool Contains(string root, string path)
    {
        string rel = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static Report Scan(string repositoryRoot, string? gameData, CancellationToken token)
    {
        string root = Path.GetFullPath(repositoryRoot);
        var scopes = new List<Scope>
        {
            new("GameViewer/Assets", Path.Combine(root,"GameViewer","Assets")),
            new("GameViewer/GameData", Path.Combine(root,"GameViewer","GameData")),
            new("GameServer/Assets", Path.Combine(root,"GameServer","Assets"))
        };
        if (!string.IsNullOrWhiteSpace(gameData)) scopes.Add(new("GameData", Path.GetFullPath(gameData)));
        else scopes.Add(new("GameData", Path.Combine(root,"GameData")));
        var findings = new List<Finding>(); int skipped = 0, nodes = 0, docs = 0, references = 0; long readBytes = 0; bool limited = false;
        void Add(string state, string path, string detail)
        {
            if (findings.Count < MaxFindings) findings.Add(new(state,path,detail)); else limited = true;
        }
        var assets = new Dictionary<string, Asset>(Cmp);
        var aliases = new Dictionary<string,List<Asset>>(Cmp);
        var documentPaths = new HashSet<string>(Cmp);
        void Alias(string key, Asset asset)
        {
            if (!aliases.TryGetValue(key,out var matches)) aliases[key] = matches = new();
            if (!matches.Contains(asset)) matches.Add(asset);
        }
        IEnumerable<string> Walk(string folder, bool code)
        {
            if (!Directory.Exists(folder)) { Add("확인 필요",folder,"폴더 없음"); skipped++; yield break; }
            bool allowed;
            try
            {
                allowed = true;
                for (DirectoryInfo? d = new(folder); d != null; d=d.Parent)
                    if (Link(d.FullName)) { allowed=false; break; }
            }
            catch { allowed = false; }
            if (!allowed) { skipped++; Add("제외",folder,"연결 폴더 또는 접근 불가"); yield break; }
            var pending = new Stack<string>(); pending.Push(folder);
            while(pending.Count>0)
            {
                token.ThrowIfCancellationRequested();
                if (nodes >= MaxNodes) { limited=true; yield break; }
                string current = pending.Pop();
                // Enumerate in a try block, materialize only up to remaining budget.
                string[] items;
                try { items=Directory.EnumerateFileSystemEntries(current).Take(MaxNodes-nodes+1).ToArray(); }
                catch (Exception ex) { skipped++; Add("제외",current,ex.Message); continue; }
                foreach (string item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (++nodes>MaxNodes) { limited=true; yield break; }
                    FileAttributes attr;
                    try { attr=File.GetAttributes(item); }
                    catch { skipped++; continue; }
                    if ((attr&FileAttributes.ReparsePoint)!=0) { skipped++; Add("제외",item,"연결 파일/폴더"); continue; }
                    if ((attr&FileAttributes.Directory)!=0)
                    {
                        string name=Path.GetFileName(item);
                        if (!SkipDirs.Contains(name) && !(code && (name.Equals("Assets",StringComparison.OrdinalIgnoreCase)||name.Equals("GameData",StringComparison.OrdinalIgnoreCase)||name.Equals("Config",StringComparison.OrdinalIgnoreCase)))) pending.Push(item);
                    }
                    else yield return item;
                }
            }
        }
        var scannedRoots = new HashSet<string>(Cmp);
        foreach (var scope in scopes)
        {
            if (Contains(scope.Root,root)) { skipped++; Add("제외",scope.Root,"저장소 전체 또는 상위 폴더는 리소스 범위로 지원하지 않음"); continue; }
            if (!scannedRoots.Add(Path.GetFullPath(scope.Root))) continue;
            foreach (string path in Walk(scope.Root,false))
            {
                if (Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase)) documentPaths.Add(path);
                if (!IsAsset(path)) continue;
                string relative=Normalize(Path.GetRelativePath(scope.Root,path));
                if (!assets.TryGetValue(path,out var asset))
                {
                    try { asset=new Asset { Path=path, Name=scope.Name+"/"+relative, Bytes=new FileInfo(path).Length }; assets.Add(path,asset); }
                    catch { skipped++; continue; }
                }
                if (!string.Equals(asset.Path,path,StringComparison.Ordinal)) { skipped++; Add("검사 오류",path,"대소문자 경로 충돌"); continue; }
                Alias(relative,asset); Alias(scope.Name+"/"+relative,asset); Alias(Path.GetFileName(scope.Root)+"/"+relative,asset);
                Alias(Path.GetFileName(path),asset);
            }
        }
        foreach (string path in Walk(Path.Combine(root,"GameViewer"),true))
            if (Path.GetExtension(path).Equals(".cs",StringComparison.OrdinalIgnoreCase)) documentPaths.Add(path);
        void Reference(string raw,string source)
        {
            if (references>=MaxReferences) { limited=true; return; }
            if (raw.Length>1024 || raw.Any(char.IsControl)) return;
            string value=Normalize(raw); if (!IsAsset(value) || !SafeRelative(value)) return;
            references++;
            string relativeSource=Contains(root,source)?Normalize(Path.GetRelativePath(root,source)):source;
            Asset? local=null;
            try { assets.TryGetValue(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!,value)),out local); } catch { }
            if (local!=null && (value.Contains('/') || source.EndsWith(".json",StringComparison.OrdinalIgnoreCase))) { Hit(local,true); return; }
            // A unique scope-qualified literal is a stronger static signal, not runtime proof.
            if (value.Contains('/') && aliases.TryGetValue(value,out var exact) && exact.Count==1 &&
                (value.StartsWith("Assets/",StringComparison.OrdinalIgnoreCase)||value.StartsWith("GameData/",StringComparison.OrdinalIgnoreCase)||value.StartsWith("GameViewer/",StringComparison.OrdinalIgnoreCase)||value.StartsWith("GameServer/",StringComparison.OrdinalIgnoreCase)))
            { Hit(exact[0],true); return; }
            if (!aliases.TryGetValue(value,out var candidates)) aliases.TryGetValue(Path.GetFileName(value),out candidates);
            if (candidates!=null)
            {
                foreach (var candidate in candidates.Take(64)) Hit(candidate,false);
                if (candidates.Count>64) limited=true;
                if (candidates.Count>1) Add("참조 모호",relativeSource,value+" | 후보 "+candidates.Count+"개");
                return;
            }
            Add("누락 후보",relativeSource,value+" | 검사 범위에서 일치 없음 (가상/동적 경로 가능)");
            void Hit(Asset a,bool strong)
            {
                if (strong) a.Exact++; else a.Candidate++;
                if (a.Evidence.Count<3 && !a.Evidence.Contains(relativeSource)) a.Evidence.Add(relativeSource);
            }
        }
        foreach(string source in documentPaths.OrderBy(p=>p,Cmp))
        {
            token.ThrowIfCancellationRequested();
            if (docs>=MaxDocuments || readBytes>=MaxTotalDocumentBytes || references>=MaxReferences) { limited=true; break; }
            try
            {
                var info=new FileInfo(source);
                if (info.Length>MaxDocumentBytes || readBytes+info.Length>MaxTotalDocumentBytes) { skipped++; limited=true; continue; }
                using var stream=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);
                if (stream.Length>MaxDocumentBytes || readBytes+stream.Length>MaxTotalDocumentBytes) { skipped++; limited=true; continue; }
                var input=BoundedJsonInput.Read(stream,(int)Math.Min(MaxDocumentBytes,MaxTotalDocumentBytes-readBytes),token);
                readBytes+=input.Length; docs++;
                if (source.EndsWith(".json",StringComparison.OrdinalIgnoreCase))
                {
                    // Manifests describe inventory, not runtime references.
                    if (Path.GetFileName(source).Equals("AssetManifest.json",StringComparison.OrdinalIgnoreCase)||Path.GetFileName(source).Equals("Manifest.json",StringComparison.OrdinalIgnoreCase)) continue;
                    using var doc=BoundedJsonInput.Parse(input,new JsonDocumentOptions { MaxDepth=128,AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip });
                    var stack=new Stack<JsonElement>(); stack.Push(doc.RootElement);
                    while(stack.Count>0 && references<MaxReferences)
                    {
                        token.ThrowIfCancellationRequested(); var value=stack.Pop();
                        if(value.ValueKind==JsonValueKind.String) Reference(value.GetString()??"",source);
                        else if(value.ValueKind==JsonValueKind.Array) foreach(var child in value.EnumerateArray()) stack.Push(child);
                        else if(value.ValueKind==JsonValueKind.Object) foreach(var child in value.EnumerateObject()) stack.Push(child.Value);
                    }
                }
                else
                {
                    using var reader=new StreamReader(new MemoryStream(input, writable:false));
                    foreach(Match m in Literal.Matches(reader.ReadToEnd()))
                    { token.ThrowIfCancellationRequested(); Reference(m.Groups["p"].Value,source); if(references>=MaxReferences) break; }
                }
            }
            catch(Exception ex) when(ex is not OperationCanceledException) { skipped++; Add("검사 오류",source,ex is JsonException?"JSON 구문 오류":ex.GetType().Name); }
        }
        foreach(var asset in assets.Values.OrderBy(a=>a.Name,Cmp))
        {
            token.ThrowIfCancellationRequested();
            string state=asset.Exact>0?"경로 참조":asset.Candidate>0?"후보 참조":"참조 미확인";
            Add(state,asset.Name,$"{asset.Bytes:N0} bytes | 경로 {asset.Exact} / 후보 {asset.Candidate} | "+string.Join(" · ",asset.Evidence));
        }
        return new(findings.ToArray(),assets.Count,docs,skipped,limited);
    }

    internal static string ManifestScript(string root,bool assets) => Path.Combine(root,"GameTool","Scripts","Client","Data","Manifest",assets?"manage_asset_manifest.py":"manage_game_data_manifest.py");
    internal static async Task<Finding> VerifyManifestAsync(string root,string folder,bool assets,string scope,CancellationToken token)
    {
        string name=assets?"AssetManifest.json":"Manifest.json";
        if(!Directory.Exists(folder)||!File.Exists(Path.Combine(folder,name))) return new("확인 필요",folder,name+" 없음 (생성하지 않음)");
        string script=ManifestScript(root,assets);
        if(!File.Exists(script)) return new("검사 오류",folder,"검증 스크립트 없음: "+script);
        var args=new List<string>{script,"verify","--root",folder};
        if(!assets) args.AddRange(new[]{"--scope",scope});
        try
        {
            // The current Python data verifier does not reject all Windows reparse points; precheck tree.
            await Task.Run(() =>
            {
                for(DirectoryInfo? d=new(folder);d!=null;d=d.Parent)
                    if(Link(d.FullName))throw new IOException("연결 폴더 거부: "+d.FullName);
                int count=0;var pending=new Stack<string>();pending.Push(folder);
                while(pending.Count>0)foreach(string node in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    token.ThrowIfCancellationRequested();
                    if(++count>MaxNodes)throw new IOException("매니페스트 검사 항목 한도 초과");
                    var attr=File.GetAttributes(node);
                    if((attr&FileAttributes.ReparsePoint)!=0)throw new IOException("연결 파일/폴더 거부: "+node);
                    if((attr&FileAttributes.Directory)!=0)pending.Push(node);
                }
            },token);
            var lines=new Queue<string>();
            int exit=await ToolProcessRunner.RunAsync("python",args,root,line=>{lock(lines){ if(lines.Count>=5)lines.Dequeue(); lines.Enqueue(IncidentAnalysisService.Redact(line));}},token);
            string detail; lock(lines) detail=string.Join(" | ",lines);
            return new(exit==0?"매니페스트 일치":"검사 오류",folder,$"exit={exit} | "+detail);
        }
        catch(Exception ex) when(ex is not OperationCanceledException) { return new("검사 오류",folder,IncidentAnalysisService.Redact(ex.Message)); }
    }
}
