using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Game.LogServer;

public sealed record CollectorOptions
{
    public string Scope { get; init; } = "";
    public int GroupId { get; init; }
    public string Directory { get; init; } = "AuditLogs";
    public string ConnectionStringEnvironment { get; init; } = "";
    public string? ExpectedDatabase { get; init; }
    public int PollIntervalMs { get; init; } = 2000;
    public string? StopFile { get; init; }
    public int BatchSize { get; init; } = 200;
    // Opt in after staging validation. Legacy per-event writer remains available.
    public bool UseBatchWrites { get; init; }
    public bool RequireNumericProjection { get; init; }
    public bool ReportBatchMetrics { get; init; }
    public int MaxEventSizeKB { get; init; } = 64;
    public int MaxFileSizeMB { get; init; } = 256;
    public string ScopeFolder => GroupId == 0 ? "Global" : "Group" + GroupId.ToString("D2", CultureInfo.InvariantCulture);
    public string Root => Path.GetFullPath(Environment.ExpandEnvironmentVariables(Directory), AppContext.BaseDirectory);

    public void Validate()
    {
        if (!((Scope == "Global" && GroupId == 0) || (Scope == "Group" && GroupId > 0)))
            throw new InvalidDataException("Invalid scope/group configuration.");
        if (string.IsNullOrWhiteSpace(Directory) || string.IsNullOrWhiteSpace(ConnectionStringEnvironment) ||
            PollIntervalMs is < 250 or > 60000 || BatchSize is < 1 or > 1000 ||
            MaxEventSizeKB is < 1 or > 1024 || MaxFileSizeMB is < 1 or > 4096 ||
            (long)BatchSize * MaxEventSizeKB > 64 * 1024)
            throw new InvalidDataException("Invalid collector limits.");
        if (StopFile != null && !Path.IsPathFullyQualified(StopFile)) throw new InvalidDataException("Invalid stop marker.");
        _ = Root;
    }

    public static CollectorOptions Load(string path)
    {
        var config = JsonSerializer.Deserialize<CollectorOptions>(File.ReadAllText(path),
            new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Empty configuration.");
        config.Validate();
        return config;
    }
}
