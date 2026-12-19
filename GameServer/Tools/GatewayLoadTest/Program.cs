using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Core.Util;

internal sealed record Settings(int Port = 0, int Clients = 100, int StartsPerSecond = 20,
    int TimeoutMs = 5000, int HoldMs = 10000, string Version = "", string Host = "127.0.0.1", int Attempts = 1, int BackoffMs = 500, int MaxBackoffMs = 10000);
internal sealed record Result(int Id, string Status, double? ConnectMs, double? RttMs, int Attempt = 1);
internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 3 || args[0] != "--local-test")
        { Console.Error.WriteLine("Usage: --local-test config.json new-report-directory"); return 2; }
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(await File.ReadAllTextAsync(args[1]), Json) ?? throw new InvalidDataException();
            if (!IPAddress.TryParse(s.Host, out var ip) || !IPAddress.IsLoopback(ip) || s.Port is < 1 or > 65535 ||
                s.Clients is < 1 or > 10000 || s.StartsPerSecond is < 1 or > 500 || s.TimeoutMs is < 100 or > 30000 ||
                s.HoldMs is < 0 or > 120000 || !ClientDataHandshake.IsVersion(s.Version) || s.Attempts is < 1 or > 5 ||
                (long)s.Clients * s.Attempts > 10000 || s.BackoffMs is < 100 or > 10000 ||
                s.MaxBackoffMs < s.BackoffMs || s.MaxBackoffMs > 30000) throw new ArgumentException("Invalid local test settings");
            string output = Path.GetFullPath(args[2]);
            if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Report path must be new");
            Directory.CreateDirectory(output);
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += handler;
            var jobs = new List<Task<Result[]>>(s.Clients);
            using var gate = new SemaphoreSlim(1);
            byte[] request = ClientDataHandshake.BuildRequest(s.Version);
            var clock = Stopwatch.StartNew();
            try
            {
                for (int i = 0; i < s.Clients && !stop.IsCancellationRequested; i++)
                {
                    jobs.Add(RunSeries(i, s, ip, request, gate, stop.Token));
                    if (i + 1 < s.Clients)
                        await Task.Delay(TimeSpan.FromMilliseconds(1000.0 / s.StartsPerSecond), stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Result[] results = (await Task.WhenAll(jobs)).SelectMany(x => x).ToArray();
            Console.CancelKeyPress -= handler;
            var rtts = results.Where(r => r.Status == "accepted" || r.Status == "not-required").Select(r => r.RttMs!.Value).OrderBy(x => x).ToArray();
            double? Percentile(double p) => rtts.Length == 0 ? null : rtts[(int)Math.Ceiling(p * rtts.Length) - 1];
            var summary = new { requested = s.Clients, started = results.Select(r => r.Id).Distinct().Count(), attempts = results.Length,
                recoveredClients = results.GroupBy(r => r.Id).Count(g => !Success(g.First()) && g.Skip(1).Any(Success)),
                successfulClients = results.GroupBy(r => r.Id).Count(g => Success(g.Last())), cancelled = stop.IsCancellationRequested,
                elapsedSeconds = clock.Elapsed.TotalSeconds, counts = results.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count()),
                successfulHandshakes = rtts.Length, p50Ms = Percentile(.5), p95Ms = Percentile(.95), p99Ms = Percentile(.99) };
            await File.WriteAllTextAsync(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(summary, Json));
            await File.WriteAllLinesAsync(Path.Combine(output, "clients.csv"), new[] { "id,attempt,status,connectMs,rttMs" }.Concat(results.Select(r => FormattableString.Invariant($"{r.Id},{r.Attempt},{r.Status},{r.ConnectMs},{r.RttMs}"))));
            Console.WriteLine(JsonSerializer.Serialize(summary, Json));
            return !stop.IsCancellationRequested && results.Length == s.Clients * s.Attempts && results.All(Success) ? 0 : 1;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }
    private static bool Success(Result r) => r.Status is "accepted" or "not-required";
    private static async Task<Result[]> RunSeries(int id, Settings s, IPAddress ip, byte[] request, SemaphoreSlim gate, CancellationToken stop)
    {
        var results = new List<Result>(s.Attempts);
        try
        {
            for (int attempt = 1; attempt <= s.Attempts; attempt++)
            {
                if (attempt > 1)
                {
                    int cap = (int)Math.Min(s.MaxBackoffMs, (long)s.BackoffMs << (attempt - 2));
                    await Task.Delay(Random.Shared.Next(cap / 2, cap + 1), stop);
                }
                Task<Result> pending;
                await gate.WaitAsync(stop);
                try
                {
                    pending = Run(id, s, ip, request, stop);
                    // Pace all attempts, including retries, through the same gate.
                    await Task.Delay((int)Math.Ceiling(1000.0 / s.StartsPerSecond));
                }
                finally { gate.Release(); }
                var result = (await pending) with { Attempt = attempt };
                results.Add(result);
                if (result.Status is "cancelled" or "update-required" or "invalid-response") break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        return results.ToArray();
    }
    private static async Task<Result> Run(int id, Settings s, IPAddress ip, byte[] request, CancellationToken stop)
    {
        double? connect = null, rtt = null;
        try
        {
            using var client = new TcpClient(ip.AddressFamily) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(s.TimeoutMs);
            long start = Stopwatch.GetTimestamp();
            await client.ConnectAsync(ip, s.Port, timeout.Token);
            connect = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            using NetworkStream stream = client.GetStream();
            timeout.CancelAfter(s.TimeoutMs);
            start = Stopwatch.GetTimestamp();
            await stream.WriteAsync(request.AsMemory(), timeout.Token);
            byte[] response = new byte[5];
            await stream.ReadExactlyAsync(response.AsMemory(), timeout.Token);
            rtt = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!ClientDataHandshake.TryReadResponse(response, out byte code)) return new(id, "invalid-response", connect, rtt);
            if (code == ClientDataHandshake.UpdateRequired) return new(id, "update-required", connect, rtt);
            timeout.CancelAfter(Timeout.Infinite);
            // A read detects FIN or unexpected data during the pre-login hold.
            if (s.HoldMs > 0)
            {
                using var hold = CancellationTokenSource.CreateLinkedTokenSource(stop);
                hold.CancelAfter(s.HoldMs);
                try
                {
                    int n = await stream.ReadAsync(new byte[1].AsMemory(), hold.Token);
                    return new(id, n == 0 ? "early-eof" : "unexpected-data", connect, rtt);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && hold.IsCancellationRequested) { }
            }
            return new(id, code == ClientDataHandshake.Accepted ? "accepted" : "not-required", connect, rtt);
        }
        catch (OperationCanceledException) { return new(id, stop.IsCancellationRequested ? "cancelled" : "timeout", connect, rtt); }
        catch (EndOfStreamException) { return new(id, "early-eof", connect, rtt); }
        catch (SocketException) { return new(id, "socket-error", connect, rtt); }
        catch (IOException) { return new(id, "io-error", connect, rtt); }
    }
}
