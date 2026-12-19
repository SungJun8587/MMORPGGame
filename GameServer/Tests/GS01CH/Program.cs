using System.Diagnostics;
using System.Runtime;
using System.Text.Json;

namespace Game.Server.Stress;

internal sealed record StressOptions(int Rounds, int Warmup, int Requests, int Monsters, int Sessions,
    int JournalSaves, int RoundTimeoutSeconds, double? MaxRetainedGrowthMiB, string Output)
{
    public static StressOptions Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || !values.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException("Expected unique --option value pairs.");
        }
        int Number(string key, int fallback, int min, int max)
        {
            if (!values.Remove(key, out string? text)) return fallback;
            if (!int.TryParse(text, out int n) || n < min || n > max)
                throw new ArgumentException($"{key}: expected {min}..{max}.");
            return n;
        }
        int rounds = Number("--rounds", 5, 2, 500);
        int warmup = Number("--warmup", 2, 1, 20);
        int requests = Number("--requests", 4096, 16, 100000);
        int monsters = Number("--monsters", 512, 16, 10000);
        int sessions = Number("--sessions", 12, 1, 128);
        int journal = Number("--journal-saves", 64, 2, 1024);
        int timeout = Number("--round-timeout-sec", 120, 15, 900);
        double? threshold = null;
        if (values.Remove("--max-retained-growth-mib", out string? limit))
        {
            if (!double.TryParse(limit, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double n) ||
                !double.IsFinite(n) || n <= 0 || n > 65536)
                throw new ArgumentException("Invalid retained growth limit (MiB).");
            threshold = n;
        }
        string output = values.Remove("--out", out string? path) ? Path.GetFullPath(path) :
            Path.Combine(Environment.CurrentDirectory, "GS01CH-" + Guid.NewGuid().ToString("N"));
        if (values.Count != 0) throw new ArgumentException("Unknown option: " + values.Keys.First());
        return new(rounds, warmup, requests, monsters, sessions, journal, timeout, threshold, output);
    }
}

internal sealed record WorkResult(string Name, long Operations, double ElapsedMs, Dictionary<string, long> Counters);
internal sealed record MemorySample(long ManagedBytes, long HeapBytes, long LohBytes, long FragmentedBytes,
    long TotalAllocatedBytes, long WorkingSetBytes, long PrivateBytes, int Gen0, int Gen1, int Gen2);
internal sealed record RoundResult(int Round, bool Warmup, double ElapsedMs,
    MemorySample Before, MemorySample After, long AllocatedDelta, WorkResult[] Work);

internal static class Program
{
    internal static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    internal static void Check(bool condition, string details)
    {
        if (!condition) throw new InvalidOperationException(details);
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, string message)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed >= StepTimeout) throw new TimeoutException(message);
            await Task.Delay(10, ct);
        }
    }

    private static MemorySample Sample(bool quiescent)
    {
        if (quiescent)
        {
            // Diagnostic samples only. Do not force GC in any production component.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        }
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long loh = info.GenerationInfo.Length > 3 ? info.GenerationInfo[3].SizeAfterBytes : -1;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new(GC.GetTotalMemory(false), info.HeapSizeBytes, loh, info.FragmentedBytes,
            GC.GetTotalAllocatedBytes(precise: true), process.WorkingSet64, process.PrivateMemorySize64,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }

    private static void WriteLine(StreamWriter output, object value) =>
        output.WriteLine(JsonSerializer.Serialize(value, Json));

    // Watchdog must also cover blocking cleanup, e.g. a regression in Zone.Stop().
    // It exits only this dedicated stress process, never an actual game server.
    private static Timer Watchdog(int seconds, string phase) =>
        new(_ =>
        {
            Console.Error.WriteLine($"GS01CH TIMEOUT: {phase}; results.jsonl may be partial.");
            Environment.Exit(124);
        }, null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--help"))
        {
            Console.WriteLine("--rounds 5 --warmup 2 --requests 4096 --monsters 512 --sessions 12 --journal-saves 64 --round-timeout-sec 120 --out PATH [--max-retained-growth-mib NUMBER]");
            return 0;
        }
        try
        {
            StressOptions o = StressOptions.Parse(args);
            Directory.CreateDirectory(o.Output);
            // CreateNew prevents mixing results from multiple benchmark runs.
            using var output = new StreamWriter(new FileStream(Path.Combine(o.Output, "results.jsonl"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            WriteLine(output, new { Type = "start", Options = o, Runtime = Environment.Version.ToString(),
                OS = Environment.OSVersion.ToString(), ProcessorCount = Environment.ProcessorCount,
                ServerGC = GCSettings.IsServerGC, Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString() });
            Console.WriteLine($"GS01CH results: {o.Output}");
            var samples = new List<long>();
            using var timers = new TimerWorkload();
            using var zone = new ZoneWorkload();
            var aoi = new AoiWorkload();
            for (int r = 1; r <= o.Warmup + o.Rounds; ++r)
            {
                using var watch = Watchdog(o.RoundTimeoutSeconds, $"round {r}");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(o.RoundTimeoutSeconds));
                bool warmup = r <= o.Warmup;
                WriteLine(output, new { Type = "round-start", Round = r, Warmup = warmup });
                Console.WriteLine($"Round {r}/{o.Warmup + o.Rounds}, warmup={warmup}");
                // Use quiescent samples to compare retention, never to estimate normal GC pauses.
                MemorySample before = Sample(true);
                var sw = Stopwatch.StartNew();
                WorkResult[] work = await Task.WhenAll(
                    Task.Run(() => timers.Run(o.Requests, cts.Token), cts.Token),
                    Task.Run(() => aoi.Run(cts.Token), cts.Token),
                    zone.RunAsync(o.Monsters, cts.Token),
                    NetworkWorkload.RunAsync(o.Sessions, cts.Token),
                    Task.Run(() => PersistenceWorkload.RunMemoryAsync(cts.Token), cts.Token),
                    Task.Run(() => PersistenceWorkload.RunJournalAsync(o.JournalSaves, cts.Token), cts.Token));
                double elapsed = sw.Elapsed.TotalMilliseconds;
                MemorySample after = Sample(true);
                long delta = after.TotalAllocatedBytes - before.TotalAllocatedBytes;
                var result = new RoundResult(r, warmup, elapsed, before, after, delta, work);
                WriteLine(output, new { Type = "round", Result = result });
                if (!warmup) samples.Add(after.ManagedBytes);
                Console.WriteLine($"  managed={after.ManagedBytes / 1048576d:F2} MiB, LOH={after.LohBytes / 1048576d:F2} MiB, allocation={delta / 1048576d:F2} MiB");
            }

            // Persistent objects are stopped before announcing success.
            using (Watchdog(o.RoundTimeoutSeconds, "shutdown")) zone.Dispose();
            long growth = samples[^1] - samples[0];
            bool pass = !o.MaxRetainedGrowthMiB.HasValue || growth <= o.MaxRetainedGrowthMiB.Value * 1048576d;
            var summary = new { Status = pass ? "Passed" : "RetainedGrowthLimitExceeded", MeasuredRounds = samples.Count,
                FirstPostGcManagedBytes = samples[0], LastPostGcManagedBytes = samples[^1], RetainedGrowthBytes = growth,
                PeakPostGcManagedBytes = samples.Max(), ThresholdMiB = o.MaxRetainedGrowthMiB,
                Note = "Post-GC managed bytes are diagnostic, not proof of a leak or its absence. Native/working set and GC allocation deltas are recorded per round." };
            WriteLine(output, new { Type = "summary", Result = summary });
            File.WriteAllText(Path.Combine(o.Output, "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{summary.Status}; retained growth {growth / 1048576d:F2} MiB");
            return pass ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
