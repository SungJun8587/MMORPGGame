using System;
using System.Collections.Generic;
using Game.ZoneCommon;
using Game.Persistence;

namespace Game.ZoneServer;

// Zone-thread-only. Endpoint indices, discovery slots and reused session IDs are
// not a proof of the original authenticated connection.
internal sealed class RecoveryRouteTable<T> where T : class
{
    private readonly Dictionary<ulong, (T Source, ulong Epoch, ulong Revision)> _routes = new();

    internal bool Track(T source, PlayerState state)
    {
        if (state.Interim || state.CharId == 0 || state.OwnershipEpoch == 0 || state.SaveRevision == 0)
            return false;
        if (_routes.TryGetValue(state.CharId, out var existing))
            return ReferenceEquals(source, existing.Source) && existing.Epoch == state.OwnershipEpoch &&
                existing.Revision == state.SaveRevision;
        _routes.Add(state.CharId, (source, state.OwnershipEpoch, state.SaveRevision));
        return true;
    }

    internal T? Find(PlayerState state)
    {
        if (!state.Interim && _routes.TryGetValue(state.CharId, out var route) &&
            route.Epoch == state.OwnershipEpoch && route.Revision == state.SaveRevision)
            return route.Source;
        return null;
    }

    internal bool Complete(T source, ZoneStateSaveAck ack)
    {
        if (!_routes.TryGetValue(ack.CharId, out var route) || !ReferenceEquals(source, route.Source) ||
            route.Epoch != ack.OwnershipEpoch || route.Revision != ack.SaveRevision)
            return false;
        return _routes.Remove(ack.CharId);
    }

    internal void ForgetSource(T source)
    {
        var ids = new List<ulong>();
        foreach (var route in _routes)
            if (ReferenceEquals(route.Value.Source, source)) ids.Add(route.Key);
        foreach (ulong id in ids) _routes.Remove(id);
    }
}

internal enum RestoreVersionDecision { Accept, IgnoreOlder, Conflict }

internal static class RestoreVersionPolicy
{
    // Only compare within the same source and character. A new connection starts
    // its own staging scope; it never inherits a previous connection's restore.
    internal static RestoreVersionDecision Compare(PlayerState incoming, PlayerState previous)
    {
        int order = PlayerState.CompareVersion(incoming, previous);
        if (order < 0) return RestoreVersionDecision.IgnoreOlder;
        if (order > 0) return RestoreVersionDecision.Accept;
        return PlayerSavePayloadHash.CompatibleEqualVersion(incoming, previous)
            ? RestoreVersionDecision.Accept : RestoreVersionDecision.Conflict;
    }
}
