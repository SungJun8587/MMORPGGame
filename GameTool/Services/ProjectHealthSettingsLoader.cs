using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.IO.Enumeration;

namespace Game.Tool;

/// <summary>Shared read-only settings and path resolution for project health and builds.</summary>
internal sealed class ProjectHealthSettingsLoader
{
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] ProtectedDirectories = { "bin", "obj", ".vs", ".git" };
    private static readonly string[] BuildExtensions = { ".sln", ".slnx", ".csproj" };

    public string RepositoryRoot { get; }
    public string SettingsPath { get; }
    public ProjectHealthSettings Settings { get; }

    private ProjectHealthSettingsLoader(string repositoryRoot, string settingsPath, ProjectHealthSettings settings)
    {
        RepositoryRoot = repositoryRoot;
        SettingsPath = settingsPath;
        Settings = settings;
    }

    public static ProjectHealthSettingsLoader Load(string repositoryRoot)
    {
        string root = Path.GetFullPath(repositoryRoot);
        string source = Path.Combine(root, "GameTool", "Config", "ProjectHealthSettings.json");
        string deployed = Path.Combine(AppContext.BaseDirectory, "Config", "ProjectHealthSettings.json");
        string path = File.Exists(source) ? source : deployed;
        try
        {
            return Parse(root, path, File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is InvalidDataException)
        {
            throw new InvalidDataException(path + " | " + ex.Message, ex);
        }
    }

    internal static ProjectHealthSettingsLoader Parse(string root, string path, string text)
    {
            var settings = JsonSerializer.Deserialize<ProjectHealthSettings>(text,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("설정 내용이 비어 있습니다.");
            if (settings.SchemaVersion != 1)
                throw new InvalidDataException("지원하지 않는 SchemaVersion입니다.");
            if (settings.Groups == null || settings.Groups.Any(g => g == null || string.IsNullOrWhiteSpace(g.Name) || g.Checks == null))
                throw new InvalidDataException("Groups 설정이 올바르지 않습니다.");
            if (settings.BuildTargets == null || settings.BuildTargets.Any(t => t == null || string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(t.Name))
                || settings.BuildTargets.Select(t => t.Id).Distinct(IgnoreCase).Count() != settings.BuildTargets.Count)
                throw new InvalidDataException("BuildTargets의 Id/Name 누락 또는 중복입니다.");
            return new ProjectHealthSettingsLoader(root, path, settings);
    }

    public void ValidateBuildSettings()
    {
        var prefs = Settings.BuildSettings ?? throw new InvalidDataException("BuildSettings 설정이 없습니다.");
        var discovery = Settings.BuildDiscovery ?? throw new InvalidDataException("BuildDiscovery 설정이 없습니다.");
        ValidateChoices(prefs.Configurations, prefs.DefaultConfiguration, new[] { "Release", "Debug" }, "Configurations");
        ValidateChoices(prefs.Operations, prefs.DefaultOperation, new[] { "build", "rebuild", "clean" }, "Operations");
        ValidatePatterns(discovery.Patterns);
        if (discovery.ExcludeDirectories == null || discovery.ExcludeDirectories.Any(p =>
            string.IsNullOrWhiteSpace(p) || p == "." || p == ".." || p.IndexOfAny(new[] { '/', '\\', ':', '*', '?' }) >= 0))
            throw new InvalidDataException("ExcludeDirectories는 폴더 이름만 허용합니다.");
    }

    private static void ValidateChoices(string[] values, string fallback, string[] allowed, string label)
    {
        if (values == null || values.Length == 0 || values.Any(v => !allowed.Contains(v, StringComparer.Ordinal))
            || values.Distinct(StringComparer.Ordinal).Count() != values.Length || !values.Contains(fallback, StringComparer.Ordinal))
            throw new InvalidDataException(label + " 또는 기본값이 올바르지 않습니다.");
    }

    public static void ValidatePatterns(string[] patterns)
    {
        if (patterns == null || patterns.Length == 0 || patterns.Any(p =>
            string.IsNullOrWhiteSpace(p) || p == "." || p == ".." || p.IndexOfAny(new[] { '/', '\\', ':' }) >= 0))
            throw new InvalidDataException("파일 패턴은 경로를 포함할 수 없습니다.");
    }

    public ProjectBuildTarget GetTarget(string id) =>
        Settings.BuildTargets.FirstOrDefault(t => IgnoreCase.Equals(t.Id, id))
        ?? throw new InvalidDataException("정의되지 않은 BuildTargetId: " + id);

    public string GetTargetDirectory(ProjectBuildTarget target) => ResolveRelative(RepositoryRoot, target.Path);

    public string ResolvePublishProject(ProjectBuildTarget target)
    {
        if (!target.Enabled || string.IsNullOrWhiteSpace(target.PublishProject))
            throw new InvalidDataException("Release 패키지 생성 대상이 아닙니다: " + target.Id);
        ValidatePublishTargetId(target.Id);
        string path = ResolveRelative(GetTargetDirectory(target), target.PublishProject);
        if (!IgnoreCase.Equals(Path.GetExtension(path), ".csproj"))
            throw new InvalidDataException("PublishProject는 .csproj 파일이어야 합니다: " + path);
        var excluded = new HashSet<string>(ProtectedDirectories, IgnoreCase);
        if (Settings.BuildDiscovery?.ExcludeDirectories is { } configured)
            excluded.UnionWith(configured);
        if (Path.GetRelativePath(RepositoryRoot, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(excluded.Contains))
            throw new InvalidDataException("제외된 프로젝트 경로입니다: " + path);
        return path;
    }

    public static void ValidatePublishTargetId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.EndsWith(".", StringComparison.Ordinal) ||
            id.EndsWith(" ", StringComparison.Ordinal))
            throw new InvalidDataException("출력 폴더로 사용할 수 없는 대상 Id: " + id);
    }

    public string ResolveCheckPath(ProjectHealthCheck check, string? gameDataRoot)
    {
        string? root = check.Root switch
        {
            "Repository" => RepositoryRoot,
            "GameData" => gameDataRoot,
            "Application" => AppContext.BaseDirectory,
            _ => throw new InvalidDataException("알 수 없는 Root: " + check.Root)
        };
        if (!string.IsNullOrWhiteSpace(check.BuildTargetId))
        {
            if (check.Root != "Repository") throw new InvalidDataException("BuildTargetId는 Repository 기준만 지원합니다.");
            root = GetTargetDirectory(GetTarget(check.BuildTargetId));
        }
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidDataException("기준 경로가 설정되지 않았습니다.");
        return ResolveRelative(root, check.Path);
    }

    // Reject absolute paths, traversal outside the base, and existing junction/symlink
    // components below the trusted base. Missing paths remain valid for health reporting.
    public static string ResolveRelative(string basePath, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)
            || relative.IndexOf(':') >= 0)
            throw new InvalidDataException("상대 경로만 허용합니다: " + relative);
        string root = Path.GetFullPath(basePath);
        string full = Path.GetFullPath(Path.Combine(root, relative));
        string back = Path.GetRelativePath(root, full);
        if (back == ".." || back.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(back))
            throw new InvalidDataException("기준 경로 밖은 접근할 수 없습니다: " + relative);
        string current = root;
        if (back != ".")
            foreach (string part in back.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("연결 폴더/파일은 지원하지 않습니다: " + current);
                }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
            }
        return full;
    }

    public ProjectBuildDiscoveryResult Discover(ProjectBuildTarget target)
    {
        ValidateBuildSettings();
        if (!target.Enabled) throw new InvalidDataException("비활성화된 빌드 대상입니다.");
        var result = new ProjectBuildDiscoveryResult();
        string directory = GetTargetDirectory(target);
        if (!Directory.Exists(directory))
        {
            result.Warnings.Add("빌드 대상 폴더 없음: " + directory);
            return result;
        }
        var discovery = Settings.BuildDiscovery!;
        var excluded = new HashSet<string>(ProtectedDirectories.Concat(discovery.ExcludeDirectories), IgnoreCase);
        var seen = new HashSet<string>(IgnoreCase);
        bool Excluded(string path) => Path.GetRelativePath(RepositoryRoot, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(excluded.Contains);
        bool IsProject(string path) => BuildExtensions.Contains(Path.GetExtension(path), IgnoreCase);
        if (Excluded(directory)) throw new InvalidDataException("제외된 빌드 대상 폴더: " + directory);

        if (target.ExplicitTargets == null) throw new InvalidDataException("ExplicitTargets는 배열이어야 합니다.");
        foreach (string relative in target.ExplicitTargets)
        {
            string path = ResolveRelative(directory, relative);
            if (!IsProject(path) || Excluded(path))
                throw new InvalidDataException("허용되지 않은 명시적 빌드 파일: " + relative);
            if (!File.Exists(path)) { result.Warnings.Add("명시적 빌드 파일 없음: " + path); continue; }
            if (seen.Add(path)) result.Paths.Add(path);
        }

        if (target.AutoDiscover)
        {
            var auto = new List<string>();
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                try
                {
                    foreach (string file in Directory.GetFiles(current))
                    {
                        if (!IsProject(file) || Excluded(file) || !discovery.Patterns.Any(pattern =>
                            FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(file), ignoreCase: true))) continue;
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        if (seen.Add(file)) auto.Add(file);
                    }
                    if (target.Recursive)
                        foreach (string child in Directory.GetDirectories(current))
                            if (!Excluded(child) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(child);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { result.Warnings.Add(current + " | " + ex.Message); }
            }
            result.Paths.AddRange(auto.OrderBy(p => Path.GetDirectoryName(p) == directory ? 0 : 1)
                .ThenBy(p => IgnoreCase.Equals(Path.GetExtension(p), ".csproj") ? 1 : 0)
                .ThenBy(p => p, IgnoreCase));
        }
        return result;
    }
}
