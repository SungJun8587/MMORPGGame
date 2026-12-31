using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Util;
using Game.Persistence;
using Game.Persistence.MySql;

namespace Game.JournalDoctor;

internal static class Program
{
    internal sealed class EntryReport
    {
        public int FifoOrdinal { get; init; }
        public Guid OperationId { get; init; }
        public long Offset { get; init; }
        public int PayloadBytes { get; init; }
        public ulong? CharId { get; set; }
        public ulong? Epoch { get; set; }
        public ulong? Revision { get; set; }
        public Guid? TransferId { get; set; }
        public bool? Release { get; set; }
        public bool? RequiresOperationReceipt { get; set; }
        public Guid? ProducerServerId { get; set; }
        public ulong? ProducerInstanceEpoch { get; set; }
        public Guid? ProducerInstanceId { get; set; }
        public ushort? OperationHashVersion { get; set; }
        public bool EarlierPendingForCharacter { get; set; }
        public ulong? DbEpoch { get; set; }
        public ulong? DbRevision { get; set; }
        public PlayerOwnershipPhase? DbOwnerPhase { get; set; }
        public bool? DbProducerBound { get; set; }
        public JournalRecoveryAssessment Assessment { get; set; } = new(JournalRecoveryStatus.NotCompared, "DB comparison not requested.");
    }

    private sealed record Options(string Path, bool CompareDb, string? Report, int MaxMiB, int MaxFrames,
        int MaxEntries, int TimeoutSeconds);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || (args.Length == 1 && args[0] == "--help"))
        {
            Console.WriteLine("Usage: Game.JournalDoctor --offline --journal PATH [--compare-db] [--report NEW.json]");
            Console.WriteLine("  --max-mib 64 --max-frames 500000 --max-entries 1000 --timeout-sec 120");
            Console.WriteLine("  DB comparison uses GS01DC_MYSQL_READONLY (SELECT-only login). No repair or write mode.");
            return args.Length == 0 ? 64 : 0;
        }

        Options options;
        try { options = Parse(args); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 64; }
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(options.TimeoutSeconds));
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            using var inspection = new DurableJournalInspection(options.Path, (long)options.MaxMiB * 1024 * 1024,
                options.MaxFrames, cancel.Token);
            return await AnalyzeAsync(inspection, options, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Do not echo raw DB error messages, secrets, or snapshot contents.
            Console.Error.WriteLine($"Inspection failed ({e.GetType().Name}); no repair was attempted. Check offline access and input.");
            return 3;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static Options Parse(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? path = null, report = null;
        bool offline = false, compare = false;
        int mib = 64, frames = 500_000, entries = 1000, seconds = 120;
        for (int i = 0; i < args.Length; ++i)
        {
            string key = args[i];
            if (!seen.Add(key)) throw new ArgumentException("Duplicate option.");
            if (key == "--offline") { offline = true; continue; }
            if (key == "--compare-db") { compare = true; continue; }
            if (key is not ("--journal" or "--report" or "--max-mib" or "--max-frames" or "--max-entries" or "--timeout-sec"))
                throw new ArgumentException("Unknown option. Use --help.");
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Missing option value.");
            string value = args[i];
            switch (key)
            {
                case "--journal": path = value; break;
                case "--report": report = value; break;
                case "--max-mib": mib = Range(value, 2, 1024); break;
                case "--max-frames": frames = Range(value, 1, 1_000_000); break;
                case "--max-entries": entries = Range(value, 1, 20_000); break;
                case "--timeout-sec": seconds = Range(value, 1, 1800); break;
            }
        }

        if (!offline || path == null) throw new ArgumentException("Stop the writer or use an offline copy; specify --offline --journal PATH.");
        if (report != null && !string.Equals(Path.GetExtension(report), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The optional report must be a new .json file.");
        return new Options(path, compare, report, mib, frames, entries, seconds);
    }

    private static int Range(string value, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
            throw new ArgumentException($"Numeric option must be within {min}..{max}.");
        return n;
    }

    private static async Task<int> AnalyzeAsync(DurableJournalInspection inspection, Options options, CancellationToken ct)
    {
        var rows = new List<EntryReport>();
        // This tracks only earlier inspected records, not simulated future DB state.
        var highest = new Dictionary<ulong, (ulong Epoch, ulong Revision)>();
        var seenCharacters = new HashSet<ulong>();
        JournalEvidenceReader? db = null;
        string? dbError = null;
        int compared = 0;
        bool cancellation = false;
        try
        {
            if (options.CompareDb && inspection.Pending.Count > 0)
            {
                string? connection = Environment.GetEnvironmentVariable("GS01DC_MYSQL_READONLY");
                if (string.IsNullOrWhiteSpace(connection)) dbError = "MissingReadOnlyConnection";
                else
                {
                    try { db = await JournalEvidenceReader.OpenAsync(connection, ct).ConfigureAwait(false); }
                    catch (Exception e) { dbError = e.GetType().Name; }
                }
            }
            int limit = Math.Min(options.MaxEntries, inspection.Pending.Count);
            for (int i = 0; i < limit; i++)
            {
                if (ct.IsCancellationRequested) { cancellation = true; break; }
                var frame = inspection.Pending[i];
                var row = new EntryReport { FifoOrdinal = i + 1, OperationId = frame.OperationId,
                    Offset = frame.Offset, PayloadBytes = frame.PayloadBytes };
                rows.Add(row);
                PlayerJournalRecord record;
                try { record = PlayerJournalRecord.Decode(inspection.ReadPendingPayload(frame)); }
                catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    row.Assessment = new(JournalRecoveryStatus.InvalidPayload, "Frame was verified, but player payload could not be decoded or changed during inspection.");
                    continue;
                }

                var s = record.State;
                row.CharId = s.CharId; row.Epoch = s.OwnershipEpoch; row.Revision = s.SaveRevision;
                row.TransferId = record.TransferId == Guid.Empty ? null : record.TransferId;
                row.Release = record.Release; row.RequiresOperationReceipt = record.RequiresReceipt;
                row.ProducerServerId=record.Producer?.ServerId;
                row.ProducerInstanceEpoch=record.Producer?.InstanceEpoch;
                row.ProducerInstanceId=record.Producer?.InstanceId;
                row.OperationHashVersion=record.RequiresReceipt
                    ? (record.Producer == null ? PlayerJournalRecord.HashVersion : PlayerJournalRecord.FencedHashVersion)
                    : null;
                row.EarlierPendingForCharacter = !seenCharacters.Add(s.CharId);
                bool priorHasSameOrHigher = highest.TryGetValue(s.CharId, out var earlier) &&
                    (earlier.Epoch > s.OwnershipEpoch || (earlier.Epoch == s.OwnershipEpoch && earlier.Revision >= s.SaveRevision));
                if (!priorHasSameOrHigher) highest[s.CharId] = (s.OwnershipEpoch, s.SaveRevision);

                if (db == null || dbError != null)
                {
                    if (options.CompareDb)
                        row.Assessment = new(JournalRecoveryStatus.DatabaseUnavailable, "No usable read-only DB snapshot.");
                    continue;
                }

                JournalDatabaseEvidence evidence;
                try { evidence = await db.ReadAsync(frame.OperationId, record, ct).ConfigureAwait(false); compared++; }
                catch (Exception e)
                {
                    dbError = e.GetType().Name;
                    row.Assessment = new(JournalRecoveryStatus.DatabaseUnavailable, "DB query failed; subsequent entries were not compared.");
                    continue;
                }
                row.DbEpoch = evidence.Version?.Epoch;
                row.DbRevision = evidence.Version?.Revision;
                row.DbOwnerPhase = evidence.Owner?.Phase;
                row.DbProducerBound = evidence.ProducerBound;
                try
                {
                    row.Assessment = JournalRecoveryAnalysis.Assess(record, evidence);
                    if (priorHasSameOrHigher && row.Assessment.Status == JournalRecoveryStatus.ReplayCandidate)
                        row.Assessment = new(JournalRecoveryStatus.PendingSequenceReview, "An earlier pending snapshot for this character has an equal or higher version; independent DB comparison cannot resolve FIFO replay.");
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException)
                {
                    row.Assessment = new(JournalRecoveryStatus.InvalidPayload, "Payload hash contract could not be evaluated.");
                }
            }
        }
        finally
        {
            if (db != null)
            {
                try { await db.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { dbError ??= e.GetType().Name; }
            }
        }

        int omitted = inspection.Pending.Count - rows.Count;
        string dbStatus = !options.CompareDb ? "NotRequested" : inspection.Pending.Count == 0 ? "NotNeeded" :
            dbError != null ? "Failed" : compared == inspection.Pending.Count ? "Compared" : "Partial";
        bool coverage = inspection.IsCompleteAuthoritative && !inspection.CompactionExists && omitted == 0 && !cancellation;
        bool noBlocker = coverage && dbError == null && rows.All(x => x.Assessment.NoBlockerObserved);
        int? firstReview = rows.FirstOrDefault(x => !x.Assessment.NoBlockerObserved)?.FifoOrdinal;
        string recommendation = !inspection.IsCompleteAuthoritative || inspection.CompactionExists
            ? "FileReviewRequired" : omitted != 0 || cancellation ? "InspectionIncomplete" :
            inspection.Pending.Count == 0 ? "NoPendingInAuthoritativeFile" :
            noBlocker ? "NoBlockerObservedInSnapshot" : "ManualReviewRequired";

        var output = new
        {
            FormatVersion = 1, GeneratedUtc = DateTimeOffset.UtcNow, ReadOnly = true,
            inspection.MainPath, inspection.InspectedPath, inspection.Source, inspection.MainExists,
            inspection.CompactionExists, inspection.ExistingLockHeld, inspection.Status, inspection.Detail,
            inspection.FileBytes, inspection.FileSha256, inspection.VerifiedBytes, inspection.UnverifiedBytes,
            inspection.MaxBytes, inspection.MaxFrames, inspection.FrameCount, inspection.EnqueuedCount,
            inspection.AckedCount, VerifiedPrefixPendingCount = inspection.Pending.Count,
            PendingListIsProvisional = !inspection.IsCompleteAuthoritative,
            ReportedPendingCount = rows.Count, OmittedPendingCount = omitted,
            DatabaseStatus = dbStatus, DatabaseErrorType = dbError, DatabaseComparedCount = compared,
            FirstReviewOrdinal = firstReview, Recommendation = recommendation,
            Notes = new[] {
                "This is read-only evidence, not an authorization to mutate or release ownership.",
                "Only the FIFO head may run next. Later rows are compared to the same DB snapshot, not simulated replay.",
                "Missing receipt does not prove rollback. Absence from this journal does not authorize receipt deletion.",
                "Do not overwrite, truncate, ACK, or replace the source based only on this report."
            },
            Entries = rows
        };
        string json = JsonSerializer.Serialize(output, Json);
        Console.WriteLine(json);
        if (options.Report != null)
        {
            try { SaveReport(options.Report, options.Path, inspection.MainPath, json); }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Report file not saved ({e.GetType().Name}); JSON was written to stdout.");
                return 3;
            }
        }
        if (dbError != null || cancellation || inspection.Source == JournalInspectionSource.None) return 3;
        return noBlocker ? 0 : 2;
    }

    private static string CanonicalParentFile(string file)
    {
        string full = Path.GetFullPath(file);
        string parent = Path.GetDirectoryName(full) ?? throw new ArgumentException("Missing directory.");
        // Resolve existing directory links from root down, including Windows junctions.
        string ResolveDirectory(DirectoryInfo d)
        {
            if (!d.Exists) return d.FullName;
            if (d.Parent == null) return d.FullName;
            string resolvedParent = ResolveDirectory(d.Parent);
            var child = new DirectoryInfo(Path.Combine(resolvedParent, d.Name));
            return child.ResolveLinkTarget(true)?.FullName ?? child.FullName;
        }
        return Path.Combine(ResolveDirectory(new DirectoryInfo(parent)), Path.GetFileName(full));
    }

    private static void SaveReport(string report, string requestedJournal, string resolvedMain, string json)
    {
        string target = CanonicalParentFile(report);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string journal in new[] { requestedJournal, resolvedMain })
        {
            foreach (string suffix in new[] { "", ".lock", ".compact" })
                if (string.Equals(target, CanonicalParentFile(journal + suffix), comparison))
                    throw new IOException("Report path overlaps protected journal file.");
        }
        // Never overwrite an existing file, including an alias or hard link.
        using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file, new UTF8Encoding(false));
        writer.WriteLine(json);
    }
}
