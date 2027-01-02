using System;
using System.IO;

namespace Core.Util;

public static class LogPathResolver
{
    public static string Resolve(string directory, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Empty log directory.", nameof(directory));
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory),
            Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory));
    }

    /// <summary>Append validated instance identifiers, never arbitrary paths.</summary>
    public static string ForInstance(string directory, params string[] segments)
    {
        string path = Resolve(directory);
        foreach (string segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment == "." || segment == ".." ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Contains('/') || segment.Contains('\\') || segment.Contains(':'))
                throw new ArgumentException("Invalid log instance identifier.", nameof(segments));
            path = Path.Combine(path, segment);
        }
        return path;
    }
}
