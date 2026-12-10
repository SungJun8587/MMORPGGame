using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Game.ZoneCommon;

namespace Game.ZoneServer;

// Preparation only: caller must authenticate the link and validate ownership,
// then recheck the link and BattleZone on its control queue before activation.
internal sealed class ZoneAdmissionAuthority
{
    private readonly RedisZoneAdmissionManager _manager;
    private readonly Guid _generation;

    internal ZoneAdmissionAuthority(IRedisCommandSender sender, uint worldId, uint zoneId, Guid generation)
    {
        _manager = new RedisZoneAdmissionManager(sender, worldId, zoneId, generation);
        _generation = generation;
    }

    internal Task<ZoneAdmissionResult> VerifyClaimAsync(Guid id, ulong session, ulong character)
        => _manager.VerifyClaimAsync(id, session, character);

    internal Task<ZoneAdmissionResult> VerifyRestoreReservationAsync(Guid generation, Guid reservation, CancellationToken ct)
        => generation == _generation && reservation != Guid.Empty
            ? _manager.VerifyCommittedAsync(reservation, ct)
            : Task.FromResult(ZoneAdmissionResult.Rejected);

    internal Task<ZoneAdmissionResult> ReleaseUnclaimedOwnedAsync(Guid generation, Guid reservation, CancellationToken ct)
        => generation == _generation && reservation != Guid.Empty
            ? _manager.ReleaseAsync(reservation, ct)
            : Task.FromResult(ZoneAdmissionResult.Rejected);

    internal Task<ZoneAdmissionResult> ReleaseClaimedOwnedAsync(Guid generation, Guid reservation,
        ulong session, ulong character, CancellationToken ct)
        => generation == _generation && reservation != Guid.Empty && session != 0 && character != 0
            ? _manager.ReleaseRemovedAsync(reservation, session, character, ct)
            : Task.FromResult(ZoneAdmissionResult.Rejected);

    // Read-only preflight. A successful result is not a claim or permission to activate.
    internal Task<ZoneAdmissionResult> VerifyOwnedReservationAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!ZoneAdmissionPackets.TryReadOwnedEnter(packet.Span, out var req, out var generation, out var reservation)
            || generation != _generation || reservation == Guid.Empty || req.ClientSessionId == 0
            || req.CharId == 0 || req.OwnershipEpoch == 0 || req.TransferId == Guid.Empty)
            return Task.FromResult(ZoneAdmissionResult.Rejected);
        return _manager.VerifyCommittedAsync(reservation, ct);
    }

    // Only a coordinator with a registered cancellation fence may call this.
    // Never retry a mutating claim after an uncertain response.
    internal Task<ZoneAdmissionResult> ClaimOwnedEnterAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!ZoneAdmissionPackets.TryReadOwnedEnter(packet.Span, out var req, out var generation, out var reservation)
            || generation != _generation || reservation == Guid.Empty || req.ClientSessionId == 0
            || req.CharId == 0 || req.OwnershipEpoch == 0 || req.TransferId == Guid.Empty)
            return Task.FromResult(ZoneAdmissionResult.Rejected);
        return _manager.ClaimActivationAsync(reservation, req.ClientSessionId, req.CharId, ct);
    }

    // Positive verification proves a claim exists, not that activation is safe.
    internal Task<ZoneAdmissionResult> VerifyOwnedClaimAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!ZoneAdmissionPackets.TryReadOwnedEnter(packet.Span, out var req, out var generation, out var reservation)
            || generation != _generation || reservation == Guid.Empty || req.ClientSessionId == 0
            || req.CharId == 0 || req.OwnershipEpoch == 0 || req.TransferId == Guid.Empty)
            return Task.FromResult(ZoneAdmissionResult.Rejected);
        return _manager.VerifyClaimAsync(reservation, req.ClientSessionId, req.CharId, ct);
    }

    internal Task<ZoneAdmissionResult> ClaimEnterAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (!ZoneAdmissionPackets.TryReadEnter(packet.Span, out var req, out var generation, out var reservation)
            || generation != _generation)
            return Task.FromResult(ZoneAdmissionResult.Rejected);
        return _manager.ClaimActivationAsync(reservation, req.ClientSessionId, req.CharId, ct);
    }
}
