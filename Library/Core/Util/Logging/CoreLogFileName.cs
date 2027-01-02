using System.Text.RegularExpressions;

namespace Core.Util;

/// <summary>Common runtime log names; historical names remain readable and manageable.</summary>
public static class CoreLogFileName
{
    private const string Levels = "DEBUG|TRACE|INFO|WARNING|ERROR";
    private const string Pattern = @"\A(?:1_(" + Levels + ")|(" + Levels + @")-)\d{6}(?:\d{2}){0,4}(?:_\d{4,})?\.log\z";
    private static readonly Regex Managed = new(Pattern, RegexOptions.CultureInvariant);
    private static readonly Regex Display = new(Pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Prefix passed to Log.BuildFileName for all new common runtime logs.</summary>
    public static string Prefix(LogType level) => level.ToString().ToUpperInvariant() + "-";

    /// <summary>Return a normalized level for a complete filename, or null for other logs.
    /// Destructive operations must use the default case-sensitive managed-name check.</summary>
    public static string? GetLevel(string fileName, bool ignoreCase = false)
    {
        var match = (ignoreCase ? Display : Managed).Match(fileName);
        if (!match.Success) return null;
        return (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).ToUpperInvariant();
    }
}
