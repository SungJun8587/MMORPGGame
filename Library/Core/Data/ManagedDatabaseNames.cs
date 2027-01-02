using System;
using System.Globalization;

namespace Core.Data;

/// <summary>Canonical physical schema names; group ID is a world, not a channel.</summary>
public static class ManagedDatabaseNames
{
    public const string Global = "GlobalDB";
    public const string GlobalLog = "GlobalLogDB";
    public static string Game(int group) => "GameDB" + Suffix(group);
    public static string Log(int group) => "LogDB" + Suffix(group);
    private static string Suffix(int group) => group > 0
        ? group.ToString("D2", CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(group));
}
