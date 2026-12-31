using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Configuration;

namespace Game.GatewayServer;

// Transitional guard: Redis never replaces the durable production recovery claim yet.
internal sealed class RedisGatewayStartupGuard : IDisposable
{
    private const string File = "GatewayServer.Features.json";
    private readonly RedisService _redis;
    private readonly RedisDistributedLease _lease;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _renew;
    private int _disposed;

    private RedisGatewayStartupGuard(RedisService redis, RedisDistributedLease lease)
    {
        _redis = redis;
        _lease = lease;
        _renew = Task.Run(RenewLoopAsync);
    }

    internal RedisService Redis => _redis;
    internal CancellationToken ShutdownToken => _stop.Token;
    internal bool IsLocallyValid => Volatile.Read(ref _disposed) == 0 && !_stop.IsCancellationRequested && _lease.IsLocallyValid;

    private static string? Read(string key) => FeatureJson.Text(File, "StartupGuard." + key);
    private static uint Id(string? value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id != 0
        ? id : throw new ArgumentException("Positive numeric WorldId and GatewayId required.");

    internal static bool TryStart(out RedisGatewayStartupGuard? guard)
    {
        guard = null;
        RedisService? redis = null;
        RedisDistributedLease? lease = null;
        try
        {
            if (!FeatureJson.Flag(File, "StartupGuard.RedisEnabled")) return true;
            uint world = Id(Read("WorldId"));
            uint gateway = Id(Read("GatewayId"));
            string host = Read("Host") ?? throw new ArgumentException("Redis host required.");
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Redis host required.");
            ushort port = ushort.Parse(Read("Port") ?? "6379", CultureInfo.InvariantCulture);
            int db = int.Parse(Read("DbIndex") ?? "0", CultureInfo.InvariantCulture);
            if (port == 0 || db < 0) throw new ArgumentException("Invalid Redis endpoint.");
            redis = new RedisService(new JobQueue());
            if (!redis.Init(new[] { new RedisNode(1, host, port, db, Read("UserId") ?? "", Read("Password") ?? "") }, 1)) return false;
            string key = FormattableString.Invariant($"mmorpg:world:{world}:gateway:{gateway}:lease");
            lease = new RedisDistributedLease(redis, key, 30000, 3000);
            if (lease.AcquireAsync().GetAwaiter().GetResult() != RedisLeaseResult.Granted || !lease.IsLocallyValid)
            {
                LogManager.Error("[RedisStartupGuard] acquisition failed: {0}", key);
                return false;
            }
            guard = new RedisGatewayStartupGuard(redis, lease);
            LogManager.Info("[RedisStartupGuard] acquired {0}; durable production guard remains enabled.", key);
            return true;
        }
        catch (Exception ex)
        {
            LogManager.Error("[RedisStartupGuard] startup failed: {0}", ex.GetType().Name);
            return false;
        }
        finally
        {
            if (guard == null)
            {
                try { if (lease != null) lease.ReleaseAsync().GetAwaiter().GetResult(); }
                finally { redis?.Dispose(); }
            }
        }
    }

    private async Task RenewLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
                if (!_lease.IsLocallyValid || await _lease.RenewAsync(_stop.Token).ConfigureAwait(false) != RedisLeaseResult.Granted)
                {
                    if (!_stop.IsCancellationRequested) Environment.FailFast("Redis startup lease lost; manual recovery required.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Environment.FailFast("Redis startup lease supervisor failed.", ex); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try
        {
            _renew.GetAwaiter().GetResult();
            _lease.ReleaseAsync().GetAwaiter().GetResult();
        }
        finally { _redis.Dispose(); _stop.Dispose(); }
    }
}
