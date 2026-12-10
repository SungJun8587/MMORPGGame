using System;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Core.Redis;
using Core.Util;
using Game.Configuration;

namespace Game.GatewayServer;

// Observational registry only. Never grants admission or durable ownership.
internal sealed class RedisZoneRegistry : IDisposable
{
    private readonly RedisService _redis;
    private readonly ZoneRouter _router;
    private readonly string _prefix;
    private readonly long _heartbeatTimeout;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _disposed;

    internal RedisZoneRegistry(RedisService redis, ZoneRouter router, long heartbeatTimeout)
    {
        _redis = redis;
        _router = router;
        _heartbeatTimeout = heartbeatTimeout;
        const string file = "GatewayServer.Features.json";
        uint world = uint.Parse(FeatureJson.Text(file, "StartupGuard.WorldId")!);
        uint gateway = uint.Parse(FeatureJson.Text(file, "StartupGuard.GatewayId")!);
        _prefix = FormattableString.Invariant($"mmorpg:world:{world}:zone-observation:{gateway}:{Guid.NewGuid():N}:");
        _loop = Task.Run(PublishAsync);
    }

    private async Task PublishAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                foreach (var node in _router.Snapshot())
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    if (!node.Session.IsConnected || !ReferenceEquals(_router.Find(node.ZoneId), node) ||
                        TimeUtil.MonotonicNowMillis() - node.LastHeartbeat > _heartbeatTimeout)
                        continue;
                    string key = _prefix + FormattableString.Invariant($"{node.ZoneId}:{node.Seq}");
                    string payload = JsonSerializer.Serialize(new {
                        node.ZoneId, node.Seq, node.Generation, node.ServerName, node.Capacity,
                        Kind = (int)node.Kind, GatewayActive = node.Active,
                        ZoneReported = node.Reported, node.LastTick, node.MaxTick,
                        ObservedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    deadline.CancelAfter(3000);
                    var result = await _redis.SendCommandAsync(new[] { "SET", key, payload, "PX", "15000" })
                        .WaitAsync(deadline.Token).ConfigureAwait(false);
                    if (result.Type == RedisType.Error)
                        LogManager.Warning("[ZoneRegistry] Redis rejected observation.");
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { LogManager.Warning("[ZoneRegistry] publish failed: {0}", ex.GetType().Name); }
            try { await Task.Delay(5000, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _loop.GetAwaiter().GetResult();
        // Unique observer keys expire naturally; never delete another observer's data.
        _stop.Dispose();
    }
}
