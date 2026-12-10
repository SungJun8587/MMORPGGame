using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

// Read-only checks, deliberately not an activation authorization. The caller must
// still fence the producer, verify staging and atomically claim the reservation.
internal static class UnifiedOwnershipPreflight
{
    internal static async Task<ZoneAdmissionResult> VerifyAsync(
        IDurablePlayerOwnershipStore store, ZoneAdmissionAuthority authority,
        ReadOnlyMemory<byte> packet, CancellationToken ct)
    {
        byte[] immutable = packet.ToArray();
        if (!ZoneAdmissionPackets.TryReadOwnedEnter(immutable, out var entry, out _, out _))
            return ZoneAdmissionResult.Rejected;
        try
        {
            var before = await store.LoadOwnershipAsync(entry.CharId, ct).ConfigureAwait(false);
            if (!Matches(before, entry)) return ZoneAdmissionResult.Rejected;
            var result = await authority.VerifyOwnedReservationAsync(immutable, ct).ConfigureAwait(false);
            if (result != ZoneAdmissionResult.Granted) return result;
            var after = await store.LoadOwnershipAsync(entry.CharId, ct).ConfigureAwait(false);
            return before == after && Matches(after, entry)
                ? ZoneAdmissionResult.Granted : ZoneAdmissionResult.Rejected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return ZoneAdmissionResult.Unavailable; }
    }

    private static bool Matches(PlayerOwnershipSnapshot? snapshot, ZoneOwnedEnter entry)
        => snapshot != null && entry.CharId != 0 && entry.OwnershipEpoch != 0
        && entry.TransferId != Guid.Empty && snapshot.CharId == entry.CharId
        && snapshot.OwnershipEpoch == entry.OwnershipEpoch && snapshot.TransferId == entry.TransferId
        && snapshot.Phase == PlayerOwnershipPhase.Active && snapshot.SaveRevision == 0;
}
