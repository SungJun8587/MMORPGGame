using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Core.Util;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.Server.GS01DE;

internal static class Program
{
    private static readonly CrashScenario[] Scenarios =
    {
        new("versioned-before-commit", CrashPoint.BeforeCommit, true),
        new("legacy-before-commit-blocks", CrashPoint.BeforeCommit, false),
        new("versioned-commit-response-lost", CrashPoint.AfterCommit, true),
        new("legacy-commit-response-lost", CrashPoint.AfterCommit, false),
        new("ack-before-cleanup", CrashPoint.BeforeCleanup, true),
        new("cleanup-before-reset", CrashPoint.AfterCleanup, true),
        new("memory-admission-not-durable", CrashPoint.BeforeCommit, true, QueueSecond: true)
    };

    private sealed record CaseResult(int Round, string Scenario, string Status, long ElapsedMs,
        string? OperationId, int? PendingBefore, int? AckedBefore, int? AppliedBefore,
        int? AppliedAfter, long? RecoverySaved, bool? RecoveryBlocked, bool? ReceiptRetained, string? Error, string? EvidenceDirectory);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static PlayerState State(ulong id, bool versioned)
    {
        var state = new PlayerState
        {
            CharId = id, Level = 5, Interim = true,
            OwnershipEpoch = versioned ? 1UL : 0UL, SaveRevision = versioned ? 1UL : 0UL
        };
        state.Items.Add(new(1, 7));
        return state;
    }

    private static string Journal(string dir) => Path.Combine(dir, "player.journal");

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "--worker")
            {
                Check(args.Length == 4, "Invalid worker arguments.");
                await RunWorkerAsync(args[1], args[2], args[3]).ConfigureAwait(false);
                return 2; // a worker must never finish normally
            }
            int rounds = 1;
            string? report = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                Check(i + 1 < args.Length && seen.Add(args[i]), "Expected unique --option value pairs.");
                switch (args[i])
                {
                    case "--rounds":
                        Check(int.TryParse(args[i + 1], out rounds) && rounds is >= 1 and <= 10, "Rounds must be 1..10.");
                        break;
                    case "--report":
                        report = Path.GetFullPath(args[i + 1]);
                        Check(Path.GetExtension(report).Equals(".json", StringComparison.OrdinalIgnoreCase), "Report must be a new .json file.");
                        break;
                    default: throw new ArgumentException("Unknown argument.");
                }
            }

            // Reserve a new report before running; never overwrite user files.
            using var reportStream = report == null ? null : new FileStream(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var results = new List<CaseResult>();
            for (int round = 1; round <= rounds; ++round)
                foreach (CrashScenario scenario in Scenarios)
                {
                    CaseResult result = await RunCaseAsync(round, scenario).ConfigureAwait(false);
                    results.Add(result);
                    Console.WriteLine($"[{result.Status}] round={round} {scenario.Name} {result.ElapsedMs}ms");
                    if (result.Error != null) Console.Error.WriteLine(result.Error);
                }
            bool passed = results.Count == rounds * Scenarios.Length && results.All(x => x.Status == "Passed");
            var summary = new
            {
                Status = passed ? "Passed" : "Failed", Rounds = rounds, ExpectedCases = rounds * Scenarios.Length,
                PassedCases = results.Count(x => x.Status == "Passed"), Cases = results,
                Scope = "Real child-process termination; file-backed test receipt model, not power-loss or real MySQL."
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            if (reportStream != null)
            {
                await JsonSerializer.SerializeAsync(reportStream, summary, new JsonSerializerOptions { WriteIndented = true }).ConfigureAwait(false);
                reportStream.Flush(true);
            }
            Console.WriteLine(json);
            return passed ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    private static async Task RunWorkerAsync(string directory, string name, string token)
    {
        string dir = Path.GetFullPath(directory);
        // No production journal or database can be selected by the runner.
        // Worker mode accepts only a fresh temp fixture bearing the parent token.
        var info = new DirectoryInfo(dir);
        Check(info.Name.StartsWith("GS01DE-", StringComparison.Ordinal) &&
            string.Equals(info.Parent?.FullName, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            Guid.TryParseExact(token, "N", out _) &&
            File.ReadAllText(Path.Combine(dir, "fixture.token")) == token &&
            !File.Exists(Journal(dir)) && !File.Exists(Path.Combine(dir, "fixture-ledger.json")),
            "Worker requires a new parent-created temporary fixture.");
        CrashScenario scenario = Scenarios.Single(x => x.Name == name);
        var backend = new CrashReceiptFixture(dir, scenario, token);
        using var store = new WriteBehindPlayerStore(backend, journalPath: Journal(dir),
            ownedQueueCapacity: 2, journalOutageRetries: 0);
        Task<bool> first = store.EnqueueJournalAsync(State(1, scenario.Versioned));
        if (scenario.QueueSecond)
        {
            await backend.GateEntered.Task.WaitAsync(TimeSpan.FromSeconds(25)).ConfigureAwait(false);
            Task<bool> second = store.EnqueueJournalAsync(State(2, true));
            Check(!first.IsCompleted && !second.IsCompleted && store.AsyncJournalPending == 2 &&
                store.JournalDurablePending == 1, "Second admission must still be memory-only.");
            backend.GateReady.TrySetResult(true);
        }
        // PauseAsync never releases; if this completes the requested gate was missed.
        await first.ConfigureAwait(false);
        throw new InvalidOperationException("Worker completed without process termination.");
    }

    private static ProcessStartInfo WorkerStart(string directory, string name, string token)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = directory
        };
        // Supports both dotnet <dll> and the generated apphost.
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("--worker");
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add(name);
        info.ArgumentList.Add(token);
        return info;
    }

    private static async Task<Guid> KillAtGateAsync(string dir, CrashScenario scenario, string token)
    {
        using Process worker = Process.Start(WorkerStart(dir, scenario.Name, token))
            ?? throw new InvalidOperationException("Cannot start crash worker.");
        Task<string> stderr = worker.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Guid operationId = Guid.Empty;
            while (await worker.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token).ConfigureAwait(false) is string line)
            {
                string prefix = $"GS01DE_GATE {token} ";
                if (line.StartsWith(prefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(line[prefix.Length..], "N", out operationId) && operationId != Guid.Empty)
                    break;
            }
            Check(operationId != Guid.Empty && !worker.HasExited, "Worker exited or did not reach the expected gate.");
            // Verify exclusive ownership while the writer process is alive.
            bool lockBlocked = false;
            try { using var other = new DurableOperationJournal(Journal(dir)); }
            catch (IOException) { lockBlocked = true; }
            Check(lockBlocked, "A second writer acquired an active journal.");
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            Check(worker.ExitCode != 0, "Worker unexpectedly exited normally.");
            return operationId;
        }
        catch (Exception e)
        {
            // Failure artifacts stay on disk, but the controlled child must not
            // continue running. Do not kill other server processes.
            throw new InvalidOperationException($"Child gate/termination failed: {e.Message}", e);
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            string errors = await stderr.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(errors)) Console.WriteLine("Worker stderr: " + errors);
        }
    }

    private static async Task<CaseResult> RunCaseAsync(int round, CrashScenario scenario)
    {
        var sw = Stopwatch.StartNew();
        var dir = Directory.CreateTempSubdirectory("GS01DE-");
        string path = Journal(dir.FullName);
        string token = Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "fixture.token"), token);
            Guid id = await KillAtGateAsync(dir.FullName, scenario, token).ConfigureAwait(false);
            var backend = new CrashReceiptFixture(dir.FullName);
            FixtureLedger before = backend.ReadLedger();
            Check(before.ApplyCount == (scenario.Committed ? 1 : 0) &&
                before.ReceiptPresent == scenario.ReceiptBefore, "Unexpected fixture state at crash point.");
            if (before.ApplyCount != 0)
                Check(before.OperationId == id && before.CharId == 1 && before.Amount == 7 &&
                    before.Revision == (scenario.Versioned ? 1UL : 0UL), "Committed fixture identity changed.");

            int pendingBefore, ackedBefore;
            string? beforeHash;
            using (var inspection = new DurableJournalInspection(path))
            {
                Check(inspection.IsCompleteAuthoritative && inspection.EnqueuedCount == 1, "Expected exactly one verified durable operation.");
                pendingBefore = inspection.Pending.Count;
                ackedBefore = inspection.AckedCount;
                beforeHash = inspection.FileSha256;
                Check(pendingBefore == (scenario.Acked ? 0 : 1) &&
                    ackedBefore == (scenario.Acked ? 1 : 0), "Crash boundary has unexpected ACK/pending state.");
                if (!scenario.Acked)
                {
                    var frame = inspection.Pending.Single();
                    Check(frame.OperationId == id, "Pending ID changed.");
                    var record = PlayerJournalRecord.Decode(inspection.ReadPendingPayload(frame));
                    Check(record.RequiresReceipt && record.State.CharId == 1 && record.State.Items.Single().Value == 7,
                        "Durable snapshot changed.");
                }
            }

            long recoverySaved = 0;
            bool blocked = false;
            WriteBehindPlayerStore? reopened = null;
            try
            {
                reopened = new WriteBehindPlayerStore(backend, journalPath: path, journalOutageRetries: 0);
            }
            catch (InvalidOperationException) when (scenario.Blocked)
            {
                blocked = true;
            }
            // Only the constructor can establish a blocked startup, not a
            // later assertion or disposal exception.
            if (reopened != null)
            {
                using (reopened)
                {
                    Check(!scenario.Blocked && !reopened.IsFaulted && reopened.JournalDurablePending == 0,
                        "Unexpectedly admitted startup or recovery did not drain.");
                    recoverySaved = reopened.Saved;
                }
            }
            Check(blocked == scenario.Blocked, "Unexpected recovery admission decision.");
            FixtureLedger after = backend.ReadLedger();
            Check(after.ApplyCount == (blocked ? 0 : 1), "Recovery applied a duplicate or lost the effect.");
            if (!scenario.Acked)
            {
                Check(backend.Attempts.Count == 1 && backend.Attempts[0] == (id, scenario.Versioned),
                    "Recovery changed the operation ID or the legacy proof-only decision.");
                Check(recoverySaved == (blocked ? 0L : 1L), "Recovery saved count incorrect.");
            }
            else Check(backend.Attempts.Count == 0 && recoverySaved == 0, "An already ACKed record replayed.");

            using (var inspection = new DurableJournalInspection(path))
            {
                Check(inspection.IsCompleteAuthoritative && inspection.Pending.Count == (blocked ? 1 : 0),
                    "Wrong post-recovery pending count.");
                if (blocked) Check(inspection.FileSha256 == beforeHash && backend.Cleanups.Count == 0, "Blocked record was modified.");
                else Check(inspection.FileBytes == 0, "Successful recovery did not reclaim completed journal.");
            }
            // Crash after ACK but before cleanup can leave a harmless DB orphan;
            // this is intentionally not inferred to be an uncommitted save.
            bool retained = scenario.Point == CrashPoint.BeforeCleanup;
            Check(after.ReceiptPresent == retained, "Wrong receipt retention after recovery.");
            if (!scenario.Acked && !blocked)
                Check(backend.Cleanups.SequenceEqual(new[] { id }), "Wrong cleanup ID.");
            else Check(backend.Cleanups.Count == 0, "Cleanup attempted for a non-replayed record.");
            if (!blocked)
                Check(after.OperationId == id && after.CharId == 1 && after.Amount == 7, "Final fixture state mismatch.");

            var result = new CaseResult(round, scenario.Name, "Passed", sw.ElapsedMilliseconds, id.ToString("N"),
                pendingBefore, ackedBefore, before.ApplyCount, after.ApplyCount, recoverySaved, blocked, retained, null, null);
            dir.Delete(true);
            return result;
        }
        catch (Exception e)
        {
            // Preserve only the temporary diagnostic fixture on a failure.
            return new CaseResult(round, scenario.Name, "Failed", sw.ElapsedMilliseconds, null,
                null, null, null, null, null, null, null, $"{e.GetType().Name}: {e.Message}", dir.FullName);
        }
    }
}
