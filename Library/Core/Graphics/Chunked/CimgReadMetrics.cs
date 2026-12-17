using System.Diagnostics;

namespace Core.Graphics.Chunked;

public readonly record struct CimgReadSnapshot(
    long Completed, long Succeeded, long Failed, long Cancelled,
    long IsolatedRequests, int Active, bool IsDisposed,
    long BytesRead, long SuccessfulPayloadBytes, long DecodedBytes,
    double IoMilliseconds, double DecodeMilliseconds, double ChecksumMilliseconds,
    double MeanReadMilliseconds, double P95ReadMilliseconds, double MaxReadMilliseconds,
    int LatencySamples, double LifetimeMiBPerSecond)
{
    public double PayloadToDecodedRatio => DecodedBytes == 0 ? 0 :
        (double)SuccessfulPayloadBytes / DecodedBytes;
}

internal sealed class CimgReadSample
{
    internal long Started, IoTicks, DecodeTicks, ChecksumTicks, BytesRead,
        DecodedBytes, SuccessPayloadBytes;
    internal bool Success, Cancelled, Isolated;
}

// All access is serialized by the reader lifetime gate. No per-read history growth.
internal sealed class CimgReadMetrics
{
    private readonly long _created = Stopwatch.GetTimestamp();
    private readonly long[] _recent = new long[512];
    private int _next, _count;
    private long _completed, _success, _failed, _cancelled, _isolated;
    private long _bytes, _payload, _decoded, _io, _decode, _crc, _total, _max;

    internal void Record(CimgReadSample s)
    {
        long elapsed = Stopwatch.GetTimestamp() - s.Started;
        _completed++;
        if (s.Success) _success++;
        else if (s.Cancelled) _cancelled++;
        else _failed++;
        if (s.Isolated) _isolated++;
        _bytes += s.BytesRead;
        _payload += s.SuccessPayloadBytes;
        _decoded += s.DecodedBytes;
        _io += s.IoTicks;
        _decode += s.DecodeTicks;
        _crc += s.ChecksumTicks;
        _total += elapsed;
        _max = Math.Max(_max, elapsed);
        _recent[_next] = elapsed;
        _next = (_next + 1) % _recent.Length;
        _count = Math.Min(_count + 1, _recent.Length);
    }

    private static double Ms(double ticks) => ticks * 1000 / Stopwatch.Frequency;

    internal CimgReadSnapshot Snapshot(int active, bool disposed)
    {
        var sorted = _recent.AsSpan(0, _count).ToArray();
        Array.Sort(sorted);
        double p95 = _count == 0 ? 0 : Ms(sorted[(int)Math.Ceiling(_count * .95) - 1]);
        double seconds = (Stopwatch.GetTimestamp() - _created) / (double)Stopwatch.Frequency;
        return new(_completed, _success, _failed, _cancelled, _isolated, active, disposed,
            _bytes, _payload, _decoded, Ms(_io), Ms(_decode), Ms(_crc),
            _completed == 0 ? 0 : Ms((double)_total / _completed), p95, Ms(_max),
            _count, seconds <= 0 ? 0 : _bytes / 1048576.0 / seconds);
    }
}
