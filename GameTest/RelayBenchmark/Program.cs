using System.Diagnostics;
using Core.Net;
using Game.Generated;
using Game.ZoneCommon;
using Game.GatewayServer;

int iterations = 100000;
if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out iterations) || iterations < 1 || iterations > 1000000)))
{
    Console.Error.WriteLine("Usage: RelayBenchmark [iterations: 1..1000000]");
    return 2;
}
byte[] payload = new byte[256];
PacketIO.WriteHeader(payload, payload.Length, 2000);
byte[] wire = new byte[ZonePacket.MaxServerPacketBytes];
var router = new ZoneRouter();
var session = new GatewayZoneSession(null!);
if (router.Register(session, 1, ZoneKind.Field, 100, "bench", 0, out _) != ZoneRegisterResult.Ok) return 1;
Console.WriteLine("scenario,iterations,elapsedMs,opsPerSecond,allocatedBytes,checksum");
Measure("router-find", () => router.Find(1) != null ? 1 : 0);
Measure("unicast-build", () => ZonePacket.BuildRelay(ZoneServerPacketType.ZoneRelayToZone, 123, payload, wire));
foreach (int count in new[] { 1, 100, 500 })
{
    ulong[] ids = Enumerable.Range(1, count).Select(i => (ulong)i).ToArray();
    Measure($"multicast-build-{count}", () => ZonePacket.BuildMulticastRelay(ids, payload, wire));
}
return 0;

void Measure(string name, Func<int> operation)
{
    for (int i = 0; i < Math.Min(iterations, 10000); i++) operation();
    long checksum = 0;
    long before = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < iterations; i++) checksum += operation();
    double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    if (checksum <= 0) throw new InvalidOperationException($"Invalid result: {name}");
    Console.WriteLine(FormattableString.Invariant($"{name},{iterations},{seconds * 1000:F3},{iterations / Math.Max(seconds, 1e-9):F1},{allocated},{checksum}"));
}
