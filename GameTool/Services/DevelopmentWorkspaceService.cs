using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Game.Tool;

internal static class DevelopmentWorkspaceService
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    internal static string StateDirectory(string root, string category) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", category,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToUpperInvariant())))[..16]);

    internal static string LatestHistory(string root, string category)
    {
        try
        {
            string file = Path.Combine(StateDirectory(root, category), "history.txt");
            return File.Exists(file) ? File.ReadLines(file).FirstOrDefault() ?? "이력 없음" : "이력 없음";
        }
        catch (Exception ex) { return "이력 조회 실패: " + ex.Message; }
    }

    internal static void AddHistory(string root, string category, string line)
    {
        string folder = StateDirectory(root, category);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "history.txt");
        var previous = File.Exists(path) ? File.ReadLines(path).Take(99).ToArray() : Array.Empty<string>();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllLines(temp, new[] { line }.Concat(previous)); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static bool Inside(string path, string directory) =>
        Comparer.Equals(path, directory) || path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<string> Projects(string directory)
    {
        if (!Directory.Exists(directory)) yield break;
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var pending = new Stack<string>(); pending.Push(directory);
        var excluded = new HashSet<string>(new[] { "bin", "obj", ".git", ".vs", "Assets", "TestResults", "Packages" }, Comparer);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string project in Directory.EnumerateFiles(current, "*.csproj", options)) yield return project;
            foreach (string child in Directory.EnumerateDirectories(current, "*", options))
                if (!excluded.Contains(Path.GetFileName(child))) pending.Push(child);
        }
    }

    internal sealed record ChangeResult(string[] Files, HashSet<string> Areas, HashSet<string> Projects, string[] Notes);

    // Git status is read-only. Preserve NUL delimiters (including names containing whitespace),
    // and both paths for renames/copies. Abort instead of falsely reporting a clean tree.
    internal static async Task<string[]> ReadChangesAsync(string root, CancellationToken token)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
            throw new DirectoryNotFoundException("저장소 루트에 .git이 없습니다: " + root);
        var info = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "--no-optional-locks", "-c", "core.quotepath=false", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--", "." })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Git 실행 실패");
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false); var error = await stderr.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidOperationException("Git 상태 조회 실패: " + error.Trim());
        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new HashSet<string>(Comparer);
        for (int i = 0; i < entries.Length; i++)
        {
            string e = entries[i];
            if (e.Length < 4 || e[2] != ' ') throw new InvalidDataException("Git 상태 형식 확인 필요");
            files.Add(e[3..]);
            if (e[0] is 'R' or 'C' || e[1] is 'R' or 'C')
            {
                if (++i >= entries.Length) throw new InvalidDataException("Git 이름 변경 경로 누락");
                files.Add(entries[i]);
            }
        }
        return files.OrderBy(x => x, Comparer).ToArray();
    }

    internal static ChangeResult Recommend(ProjectHealthSettingsLoader loader, string[] files, CancellationToken token)
    {
        var root = loader.RepositoryRoot;
        var targets = loader.Settings.BuildTargets.Where(t => t.Enabled).ToArray();
        var areas = new HashSet<string>(Comparer);
        var affectedProjects = new HashSet<string>(Comparer);
        var notes = new List<string>();
        var folders = targets.ToDictionary(t => t.Id, loader.GetTargetDirectory, Comparer);
        var projects = new HashSet<string>(Comparer);
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            projects.UnionWith(loader.Discover(target).Paths.Where(p => Comparer.Equals(Path.GetExtension(p), ".csproj")));
        }
        projects.UnionWith(Projects(Path.Combine(root, "Library")));
        var reverse = new Dictionary<string, HashSet<string>>(Comparer);
        bool uncertain = false;
        foreach (string project in projects)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var xml = XDocument.Load(project);
                foreach (var reference in xml.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                {
                    string? include = (string?)reference.Attribute("Include");
                    if (string.IsNullOrWhiteSpace(include) || include.IndexOfAny(new[] { '$', '*', '?', '@', ';', '%' }) >= 0) { uncertain = true; continue; }
                    string dependency = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, include.Replace('\\', Path.DirectorySeparatorChar)));
                    if (!reverse.TryGetValue(dependency, out var consumers)) reverse[dependency] = consumers = new HashSet<string>(Comparer);
                    consumers.Add(project);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException)
            { uncertain = true; notes.Add("참조 분석 실패: " + Path.GetRelativePath(root, project)); }
        }
        void AddArea(string path)
        {
            var deepest = folders.Where(f => Inside(path, f.Value)).OrderByDescending(f => f.Value.Length).FirstOrDefault();
            if (deepest.Key != null) areas.Add(deepest.Key);
        }
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar)));
            if (!Inside(path, root)) { notes.Add("저장소 밖 변경 경로: " + file); continue; }
            string name = Path.GetFileName(path);
            string extension = Path.GetExtension(path);
            bool shared = name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".props", StringComparison.OrdinalIgnoreCase) || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase);
            if (shared) { areas.UnionWith(targets.Select(t => t.Id)); notes.Add("공유 빌드 설정 변경: " + file); continue; }
            AddArea(path);
            var owners = projects.Where(p => Comparer.Equals(p, path) || Inside(path, Path.GetDirectoryName(p)!)).ToArray();
            var visited = new HashSet<string>(Comparer);
            var pending = new Queue<string>(owners);
            if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) pending.Enqueue(path); // deleted project
            while (pending.Count > 0)
            {
                string project = pending.Dequeue();
                if (!visited.Add(project)) continue;
                if (projects.Contains(project)) affectedProjects.Add(project);
                AddArea(project);
                if (reverse.TryGetValue(project, out var consumers)) foreach (string consumer in consumers) pending.Enqueue(consumer);
            }
            bool library = Inside(path, Path.Combine(root, "Library"));
            if (library && (uncertain || owners.Length == 0 || !visited.Any(p => folders.Values.Any(dir => Inside(p, dir)))))
            { areas.UnionWith(targets.Select(t => t.Id)); notes.Add("Library 영향 범위 불명확: 전체 권장 (" + file + ")"); }
            else if (uncertain && owners.Length > 0)
            { areas.UnionWith(targets.Select(t => t.Id)); notes.Add("일부 ProjectReference 확인 불가: 전체 권장"); }
            else if (!library && owners.Length == 0 && !folders.Values.Any(dir => Inside(path, dir)))
                notes.Add("빌드 대상 매핑 없음: " + file);
        }
        return new(files, areas, affectedProjects, notes.Distinct().ToArray());
    }

    internal sealed record TestTarget(string Path, string Kind, string Detail);

    internal static TestTarget[] DiscoverTests(string root)
    {
        string folder = Path.Combine(root, "GameTest");
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("GameTest 폴더가 없습니다: " + folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("연결된 GameTest 폴더는 지원하지 않습니다.");
        var list = new List<TestTarget>();
        foreach (string path in Projects(folder).OrderBy(p => p, Comparer))
        {
            try
            {
                var xml = XDocument.Load(path);
                var elements = xml.Descendants().ToArray();
                bool test = elements.Any(e => (e.Name.LocalName == "IsTestProject" && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) ||
                    (e.Name.LocalName == "PackageReference" && ((string?)e.Attribute("Include") ?? "").Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)));
                bool executable = elements.Any(e => e.Name.LocalName == "OutputType" && e.Value.Trim().Equals("Exe", StringComparison.OrdinalIgnoreCase));
                list.Add(new(path, test ? "test" : executable ? "run" : "unknown",
                    test ? "테스트 프로젝트" : executable ? "콘솔 회귀 테스트 후보 (수동 선택)" : "실행 방식 확인 필요"));
            }
            catch (Exception ex) { list.Add(new(path, "unknown", "프로젝트 읽기 실패: " + ex.Message)); }
        }
        return list.ToArray();
    }
}
