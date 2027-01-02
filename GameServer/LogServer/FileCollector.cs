using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Core.EventLog;

namespace Game.LogServer;

public sealed class FileCollector(CollectorOptions options, ILogStore store, Action<string> report, Action<int,long>? committed = null)
{
    private static readonly Regex Location = new(@"^Channel([0-9]{2,10})-Zone([0-9]{2,10})-Instance([0-9]{2,10})\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly JsonSerializerOptions Json = EventLogFormat.Json;

    public async Task<int> ScanAsync(CancellationToken ct)
    {
        int failures = 0;
        string scope = Path.Combine(options.Root, options.ScopeFolder);
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(scope)) { report($"Waiting for scope folder: {options.ScopeFolder}"); return 0; }
        EnsureNoLinks(scope);
        // Fixed depth only; no recursive descent into quarantine or arbitrary trees.
        foreach (var role in options.GroupId == 0 ? new[] { "AccountServer" } : new[] { "GatewayServer", "ZoneServer" })
        {
            string rolePath = Path.Combine(scope, role);
            if (!Directory.Exists(rolePath)) continue;
            EnsureNoLinks(rolePath);
            foreach (string location in Directory.EnumerateDirectories(rolePath))
            {
                ct.ThrowIfCancellationRequested();
                if (!Location.IsMatch(Path.GetFileName(location)) || IsLink(location)) continue;
                foreach (string run in Directory.EnumerateDirectories(location))
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(run);
                    if (!name.StartsWith("Run-", StringComparison.Ordinal) || !Guid.TryParseExact(name[4..], "N", out _) || IsLink(run)) continue;
                    foreach (string file in Directory.EnumerateFiles(run, "*.jsonl"))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!EventLogFormat.TryGetPrefix(Path.GetFileName(file), out _)) continue;
                        try { await ImportAsync(file, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            failures++;
                            // No raw payload, connection string, or exception message in diagnostics.
                            report($"File rejected/retry: {Path.GetRelativePath(scope, file)} ({ex.GetType().Name})");
                        }
                    }
                }
            }
        }
        return failures;
    }

    public async Task ImportAsync(string path, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(options.Root, path).Replace('\\', '/');
        var parts = relative.Split('/');
        if (parts.Length != 5 || parts[0] != options.ScopeFolder ||
            !(options.GroupId == 0 ? parts[1] == "AccountServer" : parts[1] is "GatewayServer" or "ZoneServer"))
            throw new InvalidDataException("Unexpected scope/role.");
        var loc = Location.Match(parts[2]);
        if (!loc.Success || !EventLogFormat.TryGetPrefix(parts[4], out var prefix) ||
            !parts[3].StartsWith("Run-", StringComparison.Ordinal) || !Guid.TryParseExact(parts[3][4..], "N", out var runId) || runId == Guid.Empty)
            throw new InvalidDataException("Invalid file identity.");
        int channel = int.Parse(loc.Groups[1].Value, CultureInfo.InvariantCulture);
        int zone = int.Parse(loc.Groups[2].Value, CultureInfo.InvariantCulture);
        int instance = int.Parse(loc.Groups[3].Value, CultureInfo.InvariantCulture);
        var source = new EventSource(parts[1], options.GroupId, channel, zone, instance, runId);
        if ((options.GroupId == 0 && (channel != 0 || zone != 0)) ||
            (options.GroupId > 0 && channel <= 0) || (parts[1] == "GatewayServer" && zone != 0) ||
            (parts[1] == "ZoneServer" && zone <= 0))
            throw new InvalidDataException("Invalid source coordinates.");
        // Enforce exact canonical producer paths (not alternate spellings).
        if (parts[2] != FormattableString.Invariant($"Channel{channel:D2}-Zone{zone:D2}-Instance{instance:D2}") ||
            parts[3] != $"Run-{runId:N}") throw new InvalidDataException("Noncanonical source path.");
        EnsureNoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        long length = stream.Length;
        if (length <= 0 || length > options.MaxFileSizeMB * 1048576L) throw new InvalidDataException("File size outside limits.");
        var hash = await SHA256.HashDataAsync(stream, ct);
        var identity = new FileIdentity(SHA256.HashData(Encoding.UTF8.GetBytes(relative)), relative, hash, length);
        var checkpoint = await store.ReadAsync(identity, ct);
        if (checkpoint.Offset < 0 || checkpoint.Offset > length || checkpoint.Count < 0 ||
            checkpoint.Complete != (checkpoint.Offset == length)) throw new InvalidDataException("Invalid checkpoint.");
        if (checkpoint.Complete) return;

        // Validate all records before committing any new rows; confirm checkpoint is a line boundary.
        stream.Position = 0;
        var reader = new LineReader(stream, options.MaxEventSizeKB * 1024);
        bool boundary = checkpoint.Offset == 0 && checkpoint.Count == 0;
        long count = 0;
        while (reader.Read(ct) is { } line)
        {
            _ = Parse(line, source, prefix, reader.Offset);
            count++;
            if (reader.Offset == checkpoint.Offset && count == checkpoint.Count) boundary = true;
        }
        if (!boundary || reader.Offset != length) throw new InvalidDataException("Invalid checkpoint boundary or file length.");
        stream.Position = checkpoint.Offset;
        reader = new LineReader(stream, options.MaxEventSizeKB * 1024);
        var batch = new List<LogRow>(options.BatchSize);
        while (reader.Read(ct) is { } line)
        {
            batch.Add(Parse(line, source, prefix, reader.Offset));
            if (batch.Count < options.BatchSize && reader.Offset != length) continue;
            ct.ThrowIfCancellationRequested();
            if (stream.Length != length) throw new InvalidDataException("File changed during import.");
            if (!await store.CommitAsync(identity, checkpoint, batch, ct)) return;
            // Advisory telemetry only, after the database confirms the transaction.
            try { committed?.Invoke(batch.Count,reader.Offset-checkpoint.Offset); } catch { }
            checkpoint = new Checkpoint(reader.Offset, checkpoint.Count + batch.Count, reader.Offset == length);
            batch.Clear();
        }
        if (!checkpoint.Complete) throw new InvalidDataException("Incomplete import.");
        report($"Imported: {relative} ({checkpoint.Count} events)");
    }

    private static LogRow Parse(byte[] line, EventSource expected, string category, long offset)
    {
        var envelope = JsonSerializer.Deserialize<EventEnvelope>(line, Json) ?? throw new InvalidDataException("Null event.");
        if (envelope.Source != expected || envelope.Event is null ||
            envelope.Event.TimestampUtc.Offset != TimeSpan.Zero || envelope.Event.TimestampUtc.Year < 1000 ||
            EventLogFormat.Prefix(envelope.Event.Category) != category)
            throw new InvalidDataException("Envelope mismatch.");
        EventLogFormat.ValidateEnvelope(envelope);
        if (expected.ServerRole == "AccountServer" && envelope.Event.Category is not (EventCategory.Account or EventCategory.Auth) ||
            expected.ServerRole == "ZoneServer" && envelope.Event.Economy is null && envelope.Event.Category is not (EventCategory.Session or EventCategory.Currency or EventCategory.GameplayAction or EventCategory.EquipOwnership or EventCategory.SaveEvidence))
            throw new InvalidDataException("Unexpected event role.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        return new LogRow(envelope, payload, SHA256.HashData(payload), offset);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static void EnsureNoLinks(string path)
    {
        for (string? cursor = path; cursor != null; cursor = Path.GetDirectoryName(cursor))
            if (IsLink(cursor)) throw new InvalidDataException("Reparse point is not supported.");
    }

    // The stream is buffered; offsets count raw bytes including LF, not decoded characters.
    private sealed class LineReader(FileStream stream, int limit)
    {
        public long Offset { get; private set; } = stream.Position;
        public byte[]? Read(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var line = new MemoryStream();
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                Offset++;
                if (b == 10) return line.ToArray();
                if (line.Length >= limit - 1) throw new InvalidDataException("Event exceeds line limit.");
                line.WriteByte((byte)b);
            }
            if (line.Length != 0) throw new InvalidDataException("Unterminated final event.");
            return null;
        }
    }
}
