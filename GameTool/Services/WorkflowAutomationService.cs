using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Game.Tool;

/// <summary>Read-only diagnostics; no builds, deployment, process control or database writes.</summary>
internal static class WorkflowAutomationService
{
    internal sealed record Step(string Id, string Name, bool DefaultEnabled);
    internal sealed record Recipe(string[] Order, string[] Enabled, bool StopOnFailure);
    internal sealed record Outcome(string Id, string State, string Summary);
    internal sealed record Run(DateTimeOffset Started, DateTimeOffset Finished, string Origin, Outcome[] Outcomes)
    {
        public string State => Outcomes.Any(x => x.State == "취소") ? "취소" :
            Outcomes.Any(x => x.State == "실패") ? "실패" :
            Outcomes.Any(x => x.State == "주의") ? "주의" : "통과";
    }
    internal static readonly Step[] Steps= {
        new("project","프로젝트 빌드 설정",true), new("data","GameData JSON 검사",true),
        new("assets","리소스 정적 참조 검사",true), new("logs","기존 오류 로그 확인",true),
        new("redis","로컬 Redis 읽기 전용 진단",false), new("release","최근 릴리스 무결성",false)
    };
    private static readonly ConcurrentDictionary<string,byte> Running=new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions=new(){WriteIndented=true};
    internal static Recipe DefaultRecipe()=>new(Steps.Select(s=>s.Id).ToArray(),Steps.Where(s=>s.DefaultEnabled).Select(s=>s.Id).ToArray(),true);
    private static string FilePath(string root,string name)=>Path.Combine(DevelopmentWorkspaceService.StateDirectory(root,"WorkflowAutomation"),name);
    private static T? Read<T>(string path) where T:class
    {
        if(!File.Exists(path))return null;
        if(new FileInfo(path).Length>1024*1024)throw new InvalidDataException("저장 데이터 크기 제한");
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var document=BoundedJsonInput.Parse(BoundedJsonInput.Read(stream,1024*1024,CancellationToken.None),new JsonDocumentOptions());
        return document.RootElement.Deserialize<T>();
    }
    private static void Write<T>(string path,T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,JsonSerializer.Serialize(value,JsonOptions));File.Move(temp,path,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    internal static void Validate(Recipe recipe)
    {
        var ids=Steps.Select(s=>s.Id).ToHashSet(StringComparer.Ordinal);
        if(recipe.Order==null||recipe.Enabled==null||recipe.Order.Length!=ids.Count||
            !ids.SetEquals(recipe.Order)||recipe.Enabled.Any(id=>!ids.Contains(id))||
            recipe.Enabled.Distinct().Count()!=recipe.Enabled.Length)
            throw new InvalidDataException("작업 구성 형식 오류");
    }
    internal static Recipe LoadRecipe(string root)
    {
        var recipe=Read<Recipe>(FilePath(root,"recipe.json"))??DefaultRecipe();Validate(recipe);return recipe;
    }
    internal static void SaveRecipe(string root,Recipe recipe){Validate(recipe);Write(FilePath(root,"recipe.json"),recipe);}
    internal static Run[] History(string root)
    {
        var history=Read<Run[]>(FilePath(root,"history.json"))??Array.Empty<Run>();
        if(history.Length>50||history.Any(r=>r==null||r.Outcomes==null||r.Outcomes.Length>Steps.Length||
            r.Outcomes.Any(o=>o==null||o.Id==null||o.State==null||o.Summary==null)))
            throw new InvalidDataException("작업 이력 형식 오류");
        return history;
    }
    internal static void Remember(string root,Run run)=>Write(FilePath(root,"history.json"),new[]{run}.Concat(History(root)).Take(50).ToArray());

    internal static async Task<Run> ExecuteAsync(string root,string? data,Recipe recipe,string origin,Action<Outcome> notify,CancellationToken token)
    {
        Validate(recipe);
        if(recipe.Enabled.Length==0)throw new InvalidOperationException("작업을 하나 이상 선택하세요.");
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        recipe=new Recipe(recipe.Order.ToArray(),recipe.Enabled.ToArray(),recipe.StopOnFailure);
        if(!Running.TryAdd(root,0))throw new InvalidOperationException("해당 저장소 작업이 이미 실행 중입니다.");
        try
        {
            var started=DateTimeOffset.Now;var results=new List<Outcome>();bool stopped=false;
            foreach(string id in recipe.Order.Where(id => recipe.Enabled.Contains(id)))
            {
                Outcome outcome;
                if(token.IsCancellationRequested)outcome=new(id,"취소","실행하지 않음");
                else if(stopped)outcome=new(id,"미실행","이전 단계 실패로 중단");
                else
                {
                    notify(new(id,"실행 중","검사 진행 중"));
                    try{outcome=await Task.Run(()=>CheckAsync(root,data,id,token),token);token.ThrowIfCancellationRequested();}
                    catch(OperationCanceledException) when(token.IsCancellationRequested){outcome=new(id,"취소","사용자 취소");}
                    catch(OperationCanceledException){outcome=new(id,"실패","연결 또는 작업 시간 초과");}
                    catch(Exception ex){outcome=new(id,"실패",ex.GetType().Name+" — 상세 내용은 개별 검사 화면에서 확인");}
                }
                results.Add(outcome);notify(outcome);
                if(recipe.StopOnFailure&&outcome.State=="실패")stopped=true;
            }
            return new(started,DateTimeOffset.Now,origin,results.ToArray());
        }
        finally{Running.TryRemove(root,out _);}
    }
    private static async Task<Outcome> CheckAsync(string root,string? gameData,string id,CancellationToken token)
    {
        switch(id)
        {
            case "project":
                var loader=ProjectHealthSettingsLoader.Load(root);loader.ValidateBuildSettings();ProjectBuildPlanner.ValidateHierarchy(loader);
                int enabled=0,missing=0;
                foreach(var target in loader.Settings.BuildTargets.Where(t=>t.Enabled))
                {
                    token.ThrowIfCancellationRequested();enabled++;
                    string dir=loader.GetTargetDirectory(target);
                    if(!Directory.Exists(dir)){missing++;continue;}
                    foreach(string path in target.ExplicitTargets.Concat(string.IsNullOrWhiteSpace(target.PreferredTarget)?Array.Empty<string>():new[]{target.PreferredTarget!}).Distinct(StringComparer.OrdinalIgnoreCase))
                        if(!File.Exists(ProjectHealthSettingsLoader.ResolveRelative(dir,path)))missing++;
                    if(!string.IsNullOrWhiteSpace(target.PublishProject)&&!File.Exists(loader.ResolvePublishProject(target)))missing++;
                }
                return new(id,enabled==0||missing>0?"실패":"통과",$"활성 대상 {enabled} / 누락 경로 {missing} (실제 빌드 미실행)");
            case "data":
                return CheckData(root,gameData,id,token);
            case "assets":
                var r=ResourceIntegrityService.Scan(root,gameData,token);
                int errors=r.Findings.Count(x=>x.State=="검사 오류"), candidates=r.Findings.Count(x=>x.State is "누락 후보" or "참조 모호" or "참조 미확인" or "확인 필요");
                return new(id,errors>0?"실패":r.Limited||r.Skipped>0||candidates>0||r.Resources==0?"주의":"통과",
                    $"리소스 {r.Resources:N0}, 오류 {errors:N0}, 후보 {candidates:N0}, 제외 {r.Skipped:N0}"+(r.Limited?" / 한도 도달":"")+" (삭제 판정 아님)");
            case "logs":
                var logs=IncidentAnalysisService.Scan(root,Array.Empty<string>(),token);
                int logErrors=logs.Entries.Count(x=>x.Level=="오류"),warnings=logs.Entries.Count(x=>x.Level=="경고");
                return new(id,logs.FilesRead==0||logs.FilesSkipped>0||logs.Notes.Count>0||logErrors+warnings>0?"주의":"통과",
                    $"기존 로그 {logs.FilesRead}개, 오류 {logErrors}, 경고 {warnings}, 확인 사항 {logs.Notes.Count} (현재 정상 여부 미판정)");
            case "redis":
                var opt=ServerHeartbeatProbe.Load(root);
                if(!DatabaseDiagnostics.IsLoopback(opt.Host))return new(id,"주의","외부 주소는 자동 검사하지 않음");
                var rows=await ServerHeartbeatProbe.QueryDiagnosticsAsync(opt.Host,opt.Port,opt.Database,opt.TimeoutSeconds,token);
                return new(id,rows.Any(x=>x.State=="조회 불가")?"주의":"통과",$"로컬 TCP/PING 응답, 지표 {rows.Length}개 (게임 서버 상태 미판정)");
            case "release":
                var list=ReleaseVersionStore.List(root,token);
                var latest=list.Versions.OrderByDescending(x=>x.CreatedUtc).FirstOrDefault();
                if(latest==null)return new(id,"주의","등록된 릴리스 없음");
                var diff=ReleaseVersionStore.Verify(latest,token);
                return new(id,!diff.Matches?"실패":list.Notes.Length>0?"주의":"통과",diff+" (최근 등록 버전만 검사)");
            default:throw new InvalidDataException("지원하지 않는 작업");
        }
    }
    private static Outcome CheckData(string root,string? gameData,string id,CancellationToken token)
    {
        string path=Path.GetFullPath(string.IsNullOrWhiteSpace(gameData)?Path.Combine(root,"GameData"):gameData);
        if(!Directory.Exists(path))return new(id,"주의","GameData 폴더 없음");
        string rel=Path.GetRelativePath(path,root);
        if(!Path.IsPathRooted(rel)&&rel!=".."&&!rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            return new(id,"실패","저장소 전체 또는 상위 폴더는 검사하지 않음");
        for(DirectoryInfo? d=new(path);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)return new(id,"주의","연결 폴더 제외");
        var pending=new Stack<string>();pending.Push(path);
        int visited=0,read=0,errors=0,skipped=0;long bytes=0;bool limited=false;
        while(pending.Count>0&&!limited)
        {
            token.ThrowIfCancellationRequested();
            foreach(string entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                token.ThrowIfCancellationRequested();
                if(++visited>30000||read>=1500||bytes>=64*1024*1024){limited=true;break;}
                var attr=File.GetAttributes(entry);
                if((attr&FileAttributes.ReparsePoint)!=0){skipped++;continue;}
                if((attr&FileAttributes.Directory)!=0){pending.Push(entry);continue;}
                if(!Path.GetExtension(entry).Equals(".json",StringComparison.OrdinalIgnoreCase))continue;
                long size=new FileInfo(entry).Length;
                if(size>4*1024*1024||bytes+size>64*1024*1024){skipped++;continue;}
                try
                {
                    using var stream=new FileStream(entry,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    if(stream.Length>4*1024*1024||bytes+stream.Length>64*1024*1024){skipped++;continue;}
                    var input=BoundedJsonInput.Read(stream,(int)Math.Min(4*1024*1024,64*1024*1024-bytes),token);
                    bytes+=input.Length;read++;
                    using var document=BoundedJsonInput.Parse(input,new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
                }
                catch(JsonException){errors++;}
                catch(IOException){skipped++;}
                catch(UnauthorizedAccessException){skipped++;}
            }
        }
        return new(id,errors>0?"실패":read==0||skipped>0||limited?"주의":"통과",$"JSON {read}개, 구문 오류 {errors}, 제외 {skipped}"+(limited?" / 한도 도달":"")+" (스키마·게임 규칙 미검증)");
    }
}
