using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.EventLog;

public sealed record EventRecoveryReport(int Published, int Quarantined, int AlreadyPublished, int Failed);

public static class EventFileRecovery
{
    private const int MaxLineBytes = 1024 * 1024;

    // Explicit offline recovery only. The writer's exclusive owner handle must be released.
    public static int RecoverRun(string runDirectory, int maxFileSizeMB = 1024)
    {
        var report = RecoverRunDetailed(runDirectory, maxFileSizeMB);
        if (report.Failed != 0) throw new IOException($"Recovery incomplete: {report.Failed} files require review.");
        return report.Published;
    }

    public static EventRecoveryReport RecoverRunDetailed(string runDirectory, int maxFileSizeMB = 1024)
    {
        if (maxFileSizeMB is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(maxFileSizeMB));
        runDirectory = Path.GetFullPath(runDirectory);
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(runDirectory));
        if (!name.StartsWith("Run-", StringComparison.Ordinal) || !Guid.TryParseExact(name[4..], "N", out var runId))
            throw new ArgumentException("Expected an EventLog Run directory.");
        for (var dir = new DirectoryInfo(runDirectory); dir != null; dir = dir.Parent) NoLink(dir.FullName);
        string marker = Path.Combine(runDirectory, ".owner");
        NoLink(marker);
        using var owner = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int published = 0, quarantined = 0, existing = 0, failed = 0;
        foreach (var path in Directory.EnumerateFiles(runDirectory, "*.jsonl.writing"))
        {
            if (!EventLogFormat.TryGetPrefix(Path.GetFileName(path)[..^8], out var prefix)) { failed++; continue; }
            string target = path[..^8];
            try
            {
                NoLink(path);
                long complete, length;
                bool corrupt = false;
                using (var source = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    length = source.Length;
                    if (length > maxFileSizeMB * 1048576L) { failed++; continue; }
                    complete = 0;
                    using var line = new MemoryStream();
                    int b;
                    while ((b = source.ReadByte()) != -1)
                    {
                        if (b == 10)
                        {
                            try
                            {
                                var envelope = JsonSerializer.Deserialize<EventEnvelope>(line.GetBuffer().AsSpan(0, (int)line.Length), EventFileWriter.Json);
                                if (envelope is null || envelope.Source == null || envelope.Source.RunId != runId || envelope.Event == null ||
                                    EventLogFormat.Prefix(envelope.Event.Category) != prefix)
                                    throw new InvalidDataException("Invalid event envelope");
                                EventLogFormat.ValidateEnvelope(envelope);
                            }
                            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or OverflowException)
                            { corrupt = true; break; }
                            complete = source.Position; line.SetLength(0);
                        }
                        else
                        {
                            if (line.Length >= MaxLineBytes) { corrupt = true; break; }
                            line.WriteByte((byte)b);
                        }
                    }
                    if (!corrupt && complete == length && complete != 0) source.Flush(true);
                }

                // A corrupt complete record or oversized record requires operator intervention.
                // Preserve the entire original, including preceding valid records; never publish a deceptive partial success.
                if (corrupt || complete == 0)
                {
                    Quarantine(path); quarantined++; continue;
                }

                if (File.Exists(target))
                {
                    // A previous recovery may have published the prefix before quarantining the original.
                    // Never overwrite or delete a different target.
                    NoLink(target);
                    if (!SamePrefix(path, target, complete)) { failed++; continue; }
                    Quarantine(path); quarantined++; existing++; continue;
                }
                if (complete == length)
                {
                    File.Move(path, target); published++; continue;
                }

                // Publish a flushed complete prefix, then preserve the entire original.
                // An interrupted copy leaves an ignored .recovering file; retry uses the original.
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".recovering";
                try
                {
                    using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[65536];
                        for (long remaining = complete; remaining > 0;)
                        {
                            int n = (int)Math.Min(remaining, buffer.Length);
                            source.ReadExactly(buffer.AsSpan(0, n)); output.Write(buffer, 0, n); remaining -= n;
                        }
                        output.Flush(true);
                    }
                    File.Move(temp, target); published++;
                    Quarantine(path); quarantined++;
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { failed++; }
        }
        return new(published, quarantined, existing, failed);
    }

    private static void NoLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked recovery path");
    }

    private static void Quarantine(string path)
    {
        string target = path + ".quarantine";
        if (File.Exists(target)) target += "." + Guid.NewGuid().ToString("N");
        File.Move(path, target);
    }

    private static bool SamePrefix(string sourcePath, string targetPath, long length)
    {
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.None);
        using var target = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (target.Length != length) return false;
        byte[] left = new byte[65536], right = new byte[65536];
        while (length > 0)
        {
            int n = (int)Math.Min(length, left.Length);
            source.ReadExactly(left.AsSpan(0, n)); target.ReadExactly(right.AsSpan(0, n));
            if (!left.AsSpan(0,n).SequenceEqual(right.AsSpan(0,n))) return false;
            length -= n;
        }
        return true;
    }
}
