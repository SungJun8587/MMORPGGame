using Core.EventLog;
using System.Text.Json;

if (args.Length != 0)
{
    if (args.Length != 2 || args[0] != "--recover-run") throw new ArgumentException("Usage: --recover-run <offline Run directory>");
    var result = EventFileRecovery.RecoverRunDetailed(args[1]);
    Console.WriteLine(result);
    Environment.ExitCode = result.Failed == 0 ? 0 : 1;
    return;
}

var root = Path.Combine(Path.GetTempPath(), "EventLogTest-" + Guid.NewGuid().ToString("N"));
void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
ServiceEvent Registration(int i) => new(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.RegistrationSucceeded, EventResult.Success, i);
string[] Lines(string folder) => Directory.GetFiles(folder, "*.jsonl").SelectMany(File.ReadLines).ToArray();
try
{
    var options = new EventLogOptions { Directory = root, QueueCapacity = 64, BatchSize = 32, FlushIntervalMs = 50, RotationIntervalMs = 200 };
    var source = new EventSource("AccountServer", 0, 0, 0, 1, Guid.NewGuid());
    string folder;
    await using (var writer = new EventFileWriter(options, source))
    {
        folder = writer.RunDirectory;
        Check(!Directory.EnumerateFiles(folder, "*.jsonl*").Any(), "lazy files");
        bool locked = false;
        try { EventFileRecovery.RecoverRun(folder); } catch (IOException) { locked = true; }
        Check(locked, "live run recovery denied");
        await Task.WhenAll(Enumerable.Range(1, 100).Select(i => writer.WriteAsync(Registration(i))));
        Check(writer.DurableEvents == 100 && writer.DurableBatches <= 100, "durable batch acknowledgements");
        await Task.Delay(700);
        Check(Directory.EnumerateFiles(folder, "*.jsonl").Any(), "idle rotation");
        await writer.WriteAsync(new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.LoginFailed, EventResult.InvalidCredentials, AuthMethod: AuthMethod.Password));
        await writer.WriteAsync(new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.LoginSucceeded, EventResult.Success, 100, AuthMethod: AuthMethod.Ticket));
        var receipts = new List<Task>();
        int rejected = 0;
        for (int i = 0; i < 500; i++)
            if (writer.TryWrite(Registration(i+1), out var receipt)) receipts.Add(receipt); else rejected++;
        await Task.WhenAll(receipts);
        Check(writer.RejectedEvents == rejected && writer.DurableEvents == 102 + receipts.Count, "nonblocking admission accounting");
    }
    var lines = Lines(folder);
    Check(lines.Length >= 102 && !Directory.EnumerateFiles(folder, "*.writing").Any(), "shutdown drains and seals");
    foreach (var line in lines) { using var doc = JsonDocument.Parse(line); if (doc.RootElement.GetProperty("EventVersion").GetInt32() != 1) throw new Exception("schema"); }
    Console.WriteLine("PASS schema");
    string sample = lines.First(line => line.Contains("RegistrationSucceeded"));
    string recovery = Path.Combine(folder, "ACCOUNT-20270101_9991.jsonl.writing");
    File.WriteAllText(recovery, sample + "\n{broken");
    var report = EventFileRecovery.RecoverRunDetailed(folder);
    Check(report.Published == 1 && report.Quarantined == 1 && File.Exists(recovery + ".quarantine"), "recover complete prefix and preserve original");
    string repeat = Path.Combine(folder, "ACCOUNT-20270101_9992.jsonl.writing");
    File.WriteAllText(repeat, sample + "\npartial");
    File.WriteAllText(repeat[..^8], sample + "\n");
    report = EventFileRecovery.RecoverRunDetailed(folder);
    Check(report.AlreadyPublished == 1 && File.Exists(repeat + ".quarantine"), "interrupted publication resumed");
    string corrupt = Path.Combine(folder, "ACCOUNT-20270101_9993.jsonl.writing");
    File.WriteAllText(corrupt, sample + "\n{}\n");
    report = EventFileRecovery.RecoverRunDetailed(folder);
    Check(report.Quarantined == 1 && !File.Exists(corrupt[..^8]), "corrupt complete record quarantined");
    string conflict = Path.Combine(folder, "ACCOUNT-20270101_9994.jsonl.writing");
    File.WriteAllText(conflict, sample + "\npartial");
    File.WriteAllText(conflict[..^8], "different");
    report = EventFileRecovery.RecoverRunDetailed(folder);
    Check(report.Failed == 1 && File.Exists(conflict) && File.ReadAllText(conflict[..^8]) == "different", "conflict preserved");

    var zoneSource = new EventSource("ZoneServer", 2, 3, 1, 1, Guid.NewGuid());
    string zoneFolder;
    await using (var writer = new EventFileWriter(options with { MaxFileSizeMB = 1, RotationIntervalMs = 60000, QueueCapacity = 4096, BatchSize = 128 }, zoneSource))
    {
        zoneFolder = writer.RunDirectory;
        var session = 0xF000000000000001UL;
        var entered = new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.ZoneEntered, EventResult.Success, CharacterId: 42, TransportSessionId: session);
        var exited = entered with { EventId = Guid.NewGuid(), Kind = EventKind.ZoneExited, Result = EventResult.NetworkLost };
        await writer.WriteAsync(entered);
        await writer.WriteAsync(exited);
        for (int i = 0; i < 40; i++)
            await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => writer.WriteAsync(entered with { EventId = Guid.NewGuid() })));
        Check(writer.DurableEvents == 5122, "size fixture durable count");
    }
    var parts = Directory.GetFiles(zoneFolder, "SESSION-*.jsonl");
    Check(parts.Length > 1 && parts.Any(x => x.EndsWith("_0001.jsonl")), "size rotation");
    Check(parts.All(x => new FileInfo(x).Length <= 1048576) && Lines(zoneFolder).Length == 5122, "size and record bounds");
    Check(zoneFolder.Contains("Group02") && zoneFolder.Contains("Channel03-Zone01"), "group path");
    bool invalid = false;
    try { (new ServiceEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, EventKind.ZoneEntered, EventResult.Success, TransportSessionId: 1)).Validate(); }
    catch (ArgumentException) { invalid = true; }
    Check(invalid, "zone character required");
    Console.WriteLine("ALL PASS");
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
