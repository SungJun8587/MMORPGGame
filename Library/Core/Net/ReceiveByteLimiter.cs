using System;

namespace Core.Net;

/// <summary>Single receive-thread token bucket. Counts complete framed payloads including headers.</summary>
public sealed class ReceiveByteLimiter
{
    private readonly long _capacity;
    private readonly uint _rate;
    private long _tokens;
    private long _lastMs;

    public ReceiveByteLimiter(uint bytesPerSecond, long nowMs)
    {
        _rate = bytesPerSecond;
        _capacity = (long)bytesPerSecond * 1000;
        _tokens = _capacity;
        _lastMs = nowMs;
    }

    public bool TryAcquire(int bytes, long nowMs)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        if (_rate == 0) return true;
        if (nowMs > _lastMs)
        {
            // One second refills the entire bucket; clamp before multiplication.
            long elapsed = (long)Math.Min(1000UL, unchecked((ulong)nowMs - (ulong)_lastMs));
            _tokens = Math.Min(_capacity, _tokens + elapsed * _rate);
            _lastMs = nowMs;
        }
        long cost = (long)bytes * 1000;
        if (cost > _tokens) return false;
        _tokens -= cost;
        return true;
    }
}
