using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Game.Tool;

/// <summary>Shared read-only reader for existing WorldAudit JSON reports and history.</summary>
internal static class WorldAuditHistoryReader
{
    internal sealed record Issue(string Level, string File, string Message)
    {
        internal string Key => Level + "\u001f" + File + "\u001f" + Message;
    }

    internal sealed record Snapshot(string File, DateTime CheckedUtc, IReadOnlyList<Issue> Issues)
    {
        internal int Errors => Issues.Count(i => i.Level == "ERROR");
        internal int Warnings => Issues.Count(i => i.Level == "WARN");
        internal HashSet<string> Keys => Issues.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
    }

    internal static HashSet<string> ReadKeys(JsonElement root) => ReadIssues(root).Select(i => i.Key).ToHashSet(StringComparer.Ordinal);

    internal static Snapshot Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var issues = ReadIssues(root);
        DateTime checkedUtc = root.TryGetProperty("CheckedUtc", out var date) &&
            date.TryGetDateTime(out var parsed) ? parsed : File.GetLastWriteTimeUtc(path);
        return new Snapshot(path, checkedUtc, issues);
    }

    private static List<Issue> ReadIssues(JsonElement root)
    {
        var issues = new List<Issue>();
        foreach (var item in root.GetProperty("Issues").EnumerateArray())
            issues.Add(new Issue(item.GetProperty("Level").GetString() ?? "",
                item.GetProperty("File").GetString() ?? "",
                item.GetProperty("Message").GetString() ?? ""));
        return issues;
    }

    internal static (int Added, int Resolved, int Unchanged) Compare(IEnumerable<string> current, IEnumerable<string> previous)
    {
        var now = current.ToHashSet(StringComparer.Ordinal);
        var old = previous.ToHashSet(StringComparer.Ordinal);
        return (now.Except(old).Count(), old.Except(now).Count(), now.Intersect(old).Count());
    }
}
