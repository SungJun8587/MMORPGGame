using System;
namespace Core.Net;

public readonly record struct NetworkRates(double ReceiveBytesPerSecond, double SendBytesPerSecond,
    double PacketsPerSecond, double PeakReceiveBytesPerSecond, double PeakSendBytesPerSecond, double PeakPacketsPerSecond);

/// <summary>Single consumer sampler; timestamps are monotonic milliseconds.</summary>
public sealed class NetworkRateSampler
{
    private bool _initialized;
    private long _time, _rx, _tx, _packets;
    private double _peakRx, _peakTx, _peakPackets;
    public bool TrySample(long now, NetworkCounters counters, long packets, out NetworkRates rates)
    {
        rates = default;
        if (!_initialized || now < _time || counters.ReceivedBytes < _rx || counters.SentBytes < _tx || packets < _packets)
        {
            _initialized = true;
            _time = now; _rx = counters.ReceivedBytes; _tx = counters.SentBytes; _packets = packets;
            _peakRx = _peakTx = _peakPackets = 0;
            return false;
        }
        if (now == _time) return false;
        double seconds = ((double)now - _time) / 1000;
        double rx = (counters.ReceivedBytes - _rx) / seconds;
        double tx = (counters.SentBytes - _tx) / seconds;
        double pps = (packets - _packets) / seconds;
        _peakRx = Math.Max(_peakRx, rx); _peakTx = Math.Max(_peakTx, tx); _peakPackets = Math.Max(_peakPackets, pps);
        rates = new(rx, tx, pps, _peakRx, _peakTx, _peakPackets);
        _time = now; _rx = counters.ReceivedBytes; _tx = counters.SentBytes; _packets = packets;
        return true;
    }
}
