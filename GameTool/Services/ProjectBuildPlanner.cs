using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Game.Tool;

internal sealed record BuildSelection(string AreaId, string Path, int Order);
internal sealed record BuildPlanItem(BuildSelection Selection, string? CoveredBy)
{
    public string Path => Selection.Path;
}

/// <summary>Resolve selections again before starting; only omit projects with verified solution coverage.</summary>
internal static class ProjectBuildPlanner
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    internal static string? Recommended(ProjectHealthSettingsLoader loader, ProjectBuildTarget target, IReadOnlyList<string> paths)
    {
        if (!string.IsNullOrWhiteSpace(target.PreferredTarget))
        {
            string preferred = ProjectHealthSettingsLoader.ResolveRelative(loader.GetTargetDirectory(target), target.PreferredTarget);
            // A stale explicit preference is not silently replaced.
            return paths.FirstOrDefault(p => Comparer.Equals(p, preferred));
        }
        return paths.FirstOrDefault(p => IsSolution(p) && Comparer.Equals(Path.GetDirectoryName(p), loader.GetTargetDirectory(target)))
            ?? paths.FirstOrDefault();
    }

    internal static void ValidateHierarchy(ProjectHealthSettingsLoader loader)
    {
        foreach (var target in loader.Settings.BuildTargets.Where(t => t.Enabled))
        {
            var seen = new HashSet<string>(Comparer) { target.Id };
            var current = target;
            while (!string.IsNullOrWhiteSpace(current.ParentId))
            {
                current = loader.GetTarget(current.ParentId);
                if (!seen.Add(current.Id)) throw new InvalidDataException("빌드 그룹 순환 참조: " + target.Id);
                if (!current.Enabled) throw new InvalidDataException("비활성 상위 그룹: " + current.Id);
            }
        }
    }

    internal static List<BuildPlanItem> Create(ProjectHealthSettingsLoader loader, IEnumerable<BuildSelection> selections, string configuration, string operation)
    {
        loader.ValidateBuildSettings();
        ValidateHierarchy(loader);
        var prefs = loader.Settings.BuildSettings!;
        if (!prefs.Configurations.Contains(configuration) || !prefs.Operations.Contains(operation))
            throw new InvalidDataException("빌드 옵션이 변경되었습니다. 새로 고침하세요.");
        var ordered = selections.OrderBy(s => loader.GetTarget(s.AreaId).BuildOrder).ThenBy(s => IsSolution(s.Path) ? 0 : 1).ThenBy(s => s.Path, Comparer).ToList();
        var discovered = new Dictionary<string, HashSet<string>>(Comparer);
        var unique = new List<BuildSelection>();
        var seen = new HashSet<string>(Comparer);
        foreach (var selection in ordered)
        {
            var target = loader.GetTarget(selection.AreaId);
            if (!discovered.TryGetValue(target.Id, out var paths))
            {
                paths = new HashSet<string>(loader.Discover(target).Paths, Comparer);
                discovered.Add(target.Id, paths);
            }
            if (!paths.Contains(selection.Path))
                throw new InvalidDataException("빌드 대상이 변경되었습니다: " + selection.Path);
            if (seen.Add(selection.Path)) unique.Add(selection);
        }
        var coverage = unique.Where(s => Comparer.Equals(Path.GetExtension(s.Path), ".sln"))
            .Select(s => (Solution: s.Path, Projects: ReadCoverage(s.Path, configuration))).ToList();
        return unique.Select(s => new BuildPlanItem(s,
            coverage.Where(c => c.Projects.Contains(s.Path)).Select(c => c.Solution).FirstOrDefault())).ToList();
    }

    private static bool IsSolution(string path) => Comparer.Equals(Path.GetExtension(path), ".sln")
        || Comparer.Equals(Path.GetExtension(path), ".slnx");

    // Do not infer membership from folders. Only a classic solution with one matching
    // Any CPU configuration and a matching Build.0 mapping can suppress a project.
    // SLNX / other mappings are deliberately retained, not guessed.
    private static HashSet<string> ReadCoverage(string solution, string config)
    {
        var result = new HashSet<string>(Comparer);
        try
        {
            var lines = File.ReadAllLines(solution);
            var prefix = config + "|";
            var configurations = lines.SkipWhile(l => !l.Contains("GlobalSection(SolutionConfigurationPlatforms)"))
                .Skip(1).TakeWhile(l => !l.Contains("EndGlobalSection"))
                .Select(l => l.Trim().Split('=')[0].Trim()).Where(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            string key = config + "|Any CPU";
            if (configurations.Length != 1 || !Comparer.Equals(configurations[0], key)) return result;
            var mappings = lines.Select(l => l.Trim()).ToHashSet(Comparer);
            foreach (var line in lines)
            {
                var m = Regex.Match(line, "^Project\\(\"[^\"]+\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"([^\"]+)\",\\s*\"([^\"]+)\"");
                if (!m.Success || !Comparer.Equals(Path.GetExtension(m.Groups[1].Value), ".csproj")) continue;
                string guid = m.Groups[2].Value;
                bool builds = mappings.Any(x => Regex.IsMatch(x, "^" + Regex.Escape(guid + "." + key + ".Build.0") + @"\s*=\s*" + Regex.Escape(key) + "$", RegexOptions.IgnoreCase));
                bool active = mappings.Any(x => Regex.IsMatch(x, "^" + Regex.Escape(guid + "." + key + ".ActiveCfg") + @"\s*=\s*" + Regex.Escape(key) + "$", RegexOptions.IgnoreCase));
                if (builds && active)
                    result.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solution)!, m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar))));
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        { result.Clear(); }
        return result;
    }
}
