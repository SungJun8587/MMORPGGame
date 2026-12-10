using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;

namespace Game.ZoneServer;

// One instance per registered reservation. Retain it until durable cancellation
// or activation is resolved. Never construct a replacement to retry a claim.
internal sealed class UnifiedClaimAttempt
{
    private readonly byte[] _packet;
    private readonly ZoneAdmissionAuthority _authority;
    // 0 = ready, 1 = started, 2 = cancelled before dispatch,
    // 3 = cancelled after dispatch (claim may still exist).
    private int _state;
    internal bool IsCancelled => Volatile.Read(ref _state) >= 2;
    internal bool MayHaveDispatched => Volatile.Read(ref _state) is 1 or 3;

    internal bool MatchesPacket(ReadOnlySpan<byte> packet) => packet.SequenceEqual(_packet);

    internal void Cancel()
    {
        while (true)
        {
            int state = Volatile.Read(ref _state);
            if (state >= 2) return;
            if (Interlocked.CompareExchange(ref _state, state + 2, state) == state) return;
        }
    }
    internal UnifiedClaimAttempt(ZoneAdmissionAuthority authority, ReadOnlyMemory<byte> packet)
    {
        _authority = authority;
        _packet = packet.ToArray();
    }

    internal async Task<ZoneAdmissionResult> ClaimOnceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int previous = Interlocked.CompareExchange(ref _state, 1, 0);
        if (previous != 0)
            return previous == 2 ? ZoneAdmissionResult.Rejected : ZoneAdmissionResult.Unavailable;
        try { return await _authority.ClaimOwnedEnterAsync(_packet, ct).ConfigureAwait(false); }
        catch (Exception) { return ZoneAdmissionResult.Unavailable; }
    }

    // A negative observation cannot exclude a delayed command. Keep uncertainty.
    // Even a positive observation must not be used to reactivate a cancelled entry.
    internal async Task<ZoneAdmissionResult> ObserveClaimAsync(CancellationToken ct = default)
    {
        int state = Volatile.Read(ref _state);
        if (state == 0 || state == 2) return ZoneAdmissionResult.Rejected;
        try
        {
            var result = await _authority.VerifyOwnedClaimAsync(_packet, ct).ConfigureAwait(false);
            return result == ZoneAdmissionResult.Granted ? result : ZoneAdmissionResult.Unavailable;
        }
        catch (Exception) { return ZoneAdmissionResult.Unavailable; }
    }
}
