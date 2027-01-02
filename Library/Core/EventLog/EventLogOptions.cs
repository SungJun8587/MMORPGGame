using System.Text.Json;
namespace Core.EventLog;
public sealed record EventLogOptions
{
    public bool SaveReasonEvidenceEnabled { get; init; } = false;
    public bool GameplayObservationsEnabled { get; init; } = false;
    public bool Enabled { get; init; } = true;
    public int BatchSize { get; init; } = 128;
    public int FlushIntervalMs { get; init; } = 50;
    public int LegacyGroupId { get; init; } = 1;
    public int LegacyChannelId { get; init; } = 1;
    public string Directory { get; init; } = "AuditLogs";
    public int QueueCapacity { get; init; } = 4096;
    public int RotationIntervalMs { get; init; } = 5000;
    public int MaxFileSizeMB { get; init; } = 16;
    public int MaxEventSizeKB { get; init; } = 64;
    public static EventLogOptions Read(JsonElement root) => root.TryGetProperty("EventLogging", out var section) ? section.Deserialize<EventLogOptions>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("Invalid EventLogging") : new();
    public void Validate() { if (string.IsNullOrWhiteSpace(Directory) || QueueCapacity is < 1 or > 65536 || BatchSize is < 1 or > 4096 || FlushIntervalMs is < 1 or > 5000 || LegacyGroupId <= 0 || LegacyChannelId <= 0 || RotationIntervalMs is < 100 or > 3600000 || MaxFileSizeMB is < 1 or > 1024 || MaxEventSizeKB is < 1 or > 1024 || MaxEventSizeKB > MaxFileSizeMB * 1024) throw new ArgumentException("Invalid EventLogging options"); }
}
