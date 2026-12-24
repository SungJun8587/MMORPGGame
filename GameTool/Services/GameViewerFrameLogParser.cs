using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Game.Tool;

/// <summary>Shared, culture-invariant parser for GameViewer diagnostic log records.</summary>
internal static class GameViewerFrameLogParser
{
    private static readonly Regex KindPattern = new(@"\b(PACING|NETWORK|GPU)\s", RegexOptions.Compiled);
    private static readonly Regex ValuePattern = new(@"([A-Za-z][A-Za-z0-9_]*)=([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);

    internal static bool TryParse(string line, out string kind, out Dictionary<string, double> values)
    {
        var match = KindPattern.Match(line);
        kind = match.Success ? match.Groups[1].Value : string.Empty;
        values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!match.Success) return false;
        foreach (Match value in ValuePattern.Matches(line))
            if (double.TryParse(value.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number))
                values[value.Groups[1].Value] = number;
        return true;
    }

    internal static double? ReadMetric(string line, string key)
    {
        return TryParse(line, out _, out var values) && values.TryGetValue(key, out var value) ? value : null;
    }
}
