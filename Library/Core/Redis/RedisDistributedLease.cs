using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Redis;

public enum RedisLeaseResult { Granted, Rejected, Unavailable }

/// <summary>Advisory lease only. Durable writes require database fencing.
/// Create a fresh instance for every acquisition attempt. Never reuse after loss.
/// Serialize operations on each instance. All participants must use the same primary.</summary>
public sealed class RedisDistributedLease
{
    private static readonly RedisScript AcquireScript = new RedisScript(
        "if redis.call('SET',KEYS[1],ARGV[1],'NX','PX',ARGV[2]) then return 1 end return 0");
    private static readonly RedisScript RenewScript = new RedisScript(
        "if redis.call('GET',KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE',KEYS[1],ARGV[2]) end return 0");
    private static readonly RedisScript ReleaseScript = new RedisScript(
        "if redis.call('GET',KEYS[1]) == ARGV[1] then return redis.call('DEL',KEYS[1]) end return 0");
    private readonly IRedisCommandSender _sender;
    private readonly string _key;
    private readonly string _ttl;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _safeDuration;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _started;
    private int _state; // 0 fresh, 1 held, 2 terminal
    public string OwnerToken { get; } = Guid.NewGuid().ToString("N");

    public RedisDistributedLease(IRedisCommandSender sender, string key, int ttlMs = 30000, int timeoutMs = 3000)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Lease key required", nameof(key));
        if (timeoutMs <= 0 || ttlMs <= 0 || (long)timeoutMs * 3 >= ttlMs)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "Require TTL > 3 * timeout.");
        _key = key;
        _ttl = ttlMs.ToString(CultureInfo.InvariantCulture);
        _timeout = TimeSpan.FromMilliseconds(timeoutMs);
        _safeDuration = TimeSpan.FromMilliseconds(ttlMs - timeoutMs);
    }

    public bool IsLocallyValid => Volatile.Read(ref _state) == 1 &&
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _started)) < _safeDuration;

    public Task<RedisLeaseResult> AcquireAsync(CancellationToken ct = default) => ExecuteAsync(0, ct);
    public Task<RedisLeaseResult> RenewAsync(CancellationToken ct = default) => ExecuteAsync(1, ct);
    public Task<RedisLeaseResult> ReleaseAsync(CancellationToken ct = default) => ExecuteAsync(2, ct);

    private async Task<RedisLeaseResult> ExecuteAsync(int operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (operation == 0 && _state != 0) return RedisLeaseResult.Rejected;
            if (operation == 1 && !IsLocallyValid)
            {
                Volatile.Write(ref _state, 2);
                return RedisLeaseResult.Rejected;
            }
            // Release is terminal even when the reply is lost. It may also clean up an uncertain acquisition.
            if (operation == 2) Volatile.Write(ref _state, 2);
            long previousStarted = Interlocked.Read(ref _started);
            long started = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_timeout);
            try
            {
                var script = operation == 0 ? AcquireScript : operation == 1 ? RenewScript : ReleaseScript;
                var args = operation == 2 ? new[] { OwnerToken } : new[] { OwnerToken, _ttl };
                var result = await script.RunAsync(_sender, new[] { _key }, args,
                    () => !deadline.IsCancellationRequested).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (result.Type == RedisType.Integer && result.Int64Val == 1 &&
                    !deadline.IsCancellationRequested && Stopwatch.GetElapsedTime(started) < _timeout &&
                    (operation != 1 || Stopwatch.GetElapsedTime(previousStarted) < _safeDuration))
                {
                    if (operation != 2)
                    {
                        Interlocked.Exchange(ref _started, started);
                        Volatile.Write(ref _state, 1);
                    }
                    return RedisLeaseResult.Granted;
                }
                Volatile.Write(ref _state, 2);
                return result.Type == RedisType.Integer && result.Int64Val == 0
                    ? RedisLeaseResult.Rejected : RedisLeaseResult.Unavailable;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Volatile.Write(ref _state, 2);
                throw;
            }
            catch (Exception)
            {
                Volatile.Write(ref _state, 2);
                return RedisLeaseResult.Unavailable;
            }
        }
        finally { _gate.Release(); }
    }
}
