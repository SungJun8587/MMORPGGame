using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
namespace Game.Tool;
internal sealed class ProjectAssetAudit
{
    internal sealed record Row(string Kind,string Name,int Hits,string Evidence);
    internal sealed record Result(List<Row> Rows,int TextFiles,int Skipped);
    static readonly HashSet<string> Excluded=new(StringComparer.OrdinalIgnoreCase){"bin","obj",".git",".vs","node_modules"};
    static readonly HashSet<string> Images=new(StringComparer.OrdinalIgnoreCase){".png",".jpg",".jpeg",".webp",".bmp",".dds",".tga",".gif",".ktx",".ktx2"};
    static readonly HashSet<string> Text=new(StringComparer.OrdinalIgnoreCase){".cs",".json",".csproj",".props",".targets",".xml",".glsl",".frag",".vert",".gltf",".ini",".yaml",".yml",".bat",".ps1",".csv",".xaml",".hlsl",".shader",".txt",".md",".config",".resx"};
    internal static Result Scan(string project,IEnumerable<string> sprites)
    {
        var files=new List<string>(); int skipped=0, count=0;
        void Walk(string dir) { try { foreach(var f in Directory.GetFiles(dir)) { if((File.GetAttributes(f)&FileAttributes.ReparsePoint)!=0) { skipped++; continue; } files.Add(f); } foreach(var d in Directory.GetDirectories(dir)) { if(Excluded.Contains(Path.GetFileName(d))) continue; if((File.GetAttributes(d)&FileAttributes.ReparsePoint)!=0) { skipped++; continue; } Walk(d); } } catch(IOException) { skipped++; } catch(UnauthorizedAccessException) { skipped++; } }
        Walk(project);
        var missing=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        var imageNames=files.Where(f=>Images.Contains(Path.GetExtension(f))).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var literal=new Regex(@"[""']([^""'\r\n<>|*?{}]+\.(?:png|jpe?g|webp|bmp|dds|tga|gif|ktx2?))[""']",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(5));
        var keys=sprites.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var images=files.Where(f=>Images.Contains(Path.GetExtension(f))).ToArray();
        var names=keys.Concat(images.Select(f=>Path.GetFileName(f))).Distinct(StringComparer.OrdinalIgnoreCase).Where(s=>s.Length>0).ToArray();
        var hits=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase); var evidence=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        // Exact token matches only; computed names and binary data require manual review.
        var patterns=names.Chunk(200).Select(chunk=>new Regex(@"(?<![\w.-])(?:"+string.Join("|",chunk.OrderByDescending(s=>s.Length).Select(Regex.Escape))+@")(?![\w.-])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(5))).ToArray();
        foreach(var f in files.Where(f=>Text.Contains(Path.GetExtension(f)))) {
            // Atlas definitions are evidence for image files, but not for their own sprite keys.
            bool atlasDefinition=Path.GetFileName(f).Equals("Atlas.json",StringComparison.OrdinalIgnoreCase);
            try { if(new FileInfo(f).Length>32L*1024*1024) { skipped++; continue; } string content=File.ReadAllText(f); count++;
                foreach(Match match in literal.Matches(content)) {
                    string value=match.Groups[1].Value;
                    if(value.Contains(":")||value.Contains("$")) continue;
                    string basename=Path.GetFileName(value.Replace('\\','/'));
                    if(imageNames.Contains(basename)) continue;
                    if(!missing.TryGetValue(value,out var locations)) missing[value]=locations=new();
                    string relative=Path.GetRelativePath(project,f);
                    if(locations.Count<5&&!locations.Contains(relative)) locations.Add(relative);
                }
                foreach(var pattern in patterns) foreach(Match m in pattern.Matches(content)) { string k=m.Value; if(atlasDefinition&&!imageNames.Contains(k)) continue; hits[k]=hits.GetValueOrDefault(k)+1; if(!evidence.TryGetValue(k,out var paths)) evidence[k]=paths=new(); string relative=Path.GetRelativePath(project,f); if(paths.Count<5&&!paths.Contains(relative)) paths.Add(relative); }
            } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { skipped++; }
        }
        Row Make(string kind,string name,string key)=>new(kind,name,hits.GetValueOrDefault(key),evidence.TryGetValue(key,out var p)?string.Join("; ",p):"");
        return new Result(keys.Select(k=>Make("Sprite",k,k)).Concat(images.Select(f=>Make("Image",Path.GetRelativePath(project,f),Path.GetFileName(f)))).Concat(missing.Select(p=>new Row("MissingImageCandidate",p.Key,0,string.Join("; ",p.Value)))).ToList(),count,skipped);
    }
}
