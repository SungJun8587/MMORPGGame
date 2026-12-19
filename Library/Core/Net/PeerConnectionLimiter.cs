using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace Core.Net;

/// <summary>TCP admission reservations for live peers only. No history of rejected IPs is retained.</summary>
internal sealed class PeerConnectionLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, int> _counts = new();
    private readonly int _limit;
    private int _reserved;

    public PeerConnectionLimiter(int limit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        _limit = limit;
    }

    public Lease? TryAcquire(IPAddress? address)
    {
        if (address == null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        lock (_gate)
        {
            _counts.TryGetValue(address, out int count);
            if (count >= _limit) return null;
            var lease = new Lease(this, address);
            _counts[address] = count + 1;
            _reserved++;
            return lease;
        }
    }

    public (int Peers, int Reserved) Snapshot()
    {
        lock (_gate) return (_counts.Count, _reserved);
    }

    private void Release(IPAddress address)
    {
        lock (_gate)
        {
            int count = _counts[address];
            if (count == 1) _counts.Remove(address);
            else _counts[address] = count - 1;
            _reserved--;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private PeerConnectionLimiter? _owner;
        private readonly IPAddress _address;

        internal Lease(PeerConnectionLimiter owner, IPAddress address)
        {
            _owner = owner;
            _address = address;
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_address);
    }
}

/// <summary>Inbound TCP per-peer admission statistics. Reservations include sessions being constructed or cleaned up.</summary>
public readonly record struct PeerAdmissionSnapshot(int MaxSessionsPerIp, int ActivePeers, int ReservedSlots, long Rejected);
