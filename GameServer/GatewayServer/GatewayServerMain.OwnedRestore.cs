using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Game.Persistence;
using Game.Generated;
using Core.Util;
using Game.ZoneCommon;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private sealed class OwnedExchange
    {
        public readonly GatewayZoneSession Session;
        public readonly ZoneOwnedRestore Restore;
        public readonly ZoneOwnedActivate Activate;
        public readonly TaskCompletionSource<bool> Restored = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActivationSent;
        public int RestoreSent;
        public readonly ZoneAdmissionBinding? Admission;
        public readonly TaskCompletionSource<bool> Authorized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OwnedExchange(GatewayZoneSession session, ZoneOwnedRestore restore, ulong clientId, ZoneAdmissionBinding? admission = null)
        {
            Session = session;
            Admission = admission;
            Restore = restore;
            Activate = new ZoneOwnedActivate { CharId = restore.State.CharId, OwnershipEpoch = restore.State.OwnershipEpoch, TransferId = restore.TransferId, ClientSessionId = clientId };
        }
    }

    private readonly ConcurrentDictionary<ulong, OwnedExchange> _ownedExchanges = new();
    private readonly OwnedSessionBindings _ownedBindings = new();

    private bool IsOwnedSaveLink(GatewayZoneSession session) => _zoneAuthKey != null && session.IsAuthenticated && session.ZoneId != 0 && ReferenceEquals(_router.Find(session.ZoneId)?.Session, session);

    private bool IsOwnedExchangeLink(GatewayZoneSession session) => session.IsConnected && IsOwnedSaveLink(session) && Volatile.Read(ref _stopping) == 0;

    // Deliberately not called by legacy admission. Caller must serialize ownership,
    // fence producers and recover ambiguous outcomes before allowing gameplay.
    private async Task<PlayerOwnershipSnapshot?> RestoreAndAuthorizeOwnedAsync(GatewayZoneSession session, PlayerOwnershipSnapshot reserved, GatewayClientSession client, Action markRestoreAttempted, CancellationToken ct, ZoneAdmissionBinding? admission = null)
    {
        ulong clientId = client.ClientSessionId;
        WriteBehindPlayerStore? store = _store;
        if (!_options.ExperimentalOwnershipTransfer || store == null || clientId == 0 || !IsOwnedExchangeLink(session)) return null;
        if (_distributedAdmission != (admission != null)) return null;
        bool Current() => IsOwnedExchangeLink(session) && (admission == null ||
            (session.Node != null && admission.MatchesNode(session.Node) && !admission.LeaveRequested));
        if (!Current()) return null;
        // Caller already holds the exact durable reservation and serialized admission.
        // Never reuse the old process-local player snapshot for this new ownership epoch.
        _states.TryRemove(reserved.CharId, out _);
        // Before PrepareOwnedRestoreAsync can mutate durable state, retain the
        // exact reservation and ownership identity. Failure remains fenced.
        if (admission != null && !TrackEarlyUnifiedRestore(client, session, admission, reserved)) return null;
        bool succeeded = false;
        try
        {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        ZoneOwnedRestore? restore = await store.PrepareOwnedRestoreAsync(reserved, 2000, token).ConfigureAwait(false);
        if (!restore.HasValue || !Current()) return null;
        var exchange = new OwnedExchange(session, restore.Value, clientId, admission);
        if (!_ownedExchanges.TryAdd(reserved.CharId, exchange)) return null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Current()) return null;
            if (admission != null && !MarkEarlyUnifiedRestoreSent(admission, reserved)) return null;
            markRestoreAttempted();
            Volatile.Write(ref exchange.RestoreSent, 1);
            if (!(admission == null ? session.SendPacket(exchange.Restore) :
                session.Send(ZoneAdmissionPackets.BuildOwnedRestore(exchange.Restore, admission.Generation, admission.ReservationId)))) return null;
            if (!await exchange.Restored.Task.WaitAsync(token).ConfigureAwait(false) || !Current()) return null;
            Volatile.Write(ref exchange.ActivationSent, 1);
            if (!(admission == null ? session.SendPacket(exchange.Activate) :
                session.Send(ZoneAdmissionPackets.BuildOwnedActivate(exchange.Activate, admission.Generation, admission.ReservationId)))) return null;
            if (!await exchange.Authorized.Task.WaitAsync(token).ConfigureAwait(false) || !Current()) return null;
            token.ThrowIfCancellationRequested();
            // Authorization ACK does not admit a player. Commit metadata only.
            var active = await store.TransitionDurableOwnershipAsync(reserved with { Phase = PlayerOwnershipPhase.Restoring }, PlayerOwnershipPhase.Active, 2000, token).ConfigureAwait(false);
            if (active == null || !Current()) return null;
            var binding = new OwnedSessionBinding(session, reserved) { AccountClient = client };
            if (!BindOwnedClaim(client, binding)) return null;
            if (!_ownedBindings.TryAdd(binding)) return null;
            if (!Current())
            {
                _ownedBindings.TryRemove(binding);
                return null;
            }
            succeeded = true;
            return active;
        }
        finally
        {
            ((ICollection<KeyValuePair<ulong, OwnedExchange>>)_ownedExchanges).Remove(new(reserved.CharId, exchange));
        }
            }
        finally
        {
            if (!succeeded && admission != null && _earlyUnifiedRestores.TryGetValue(admission.ReservationId, out var early))
            {
                admission.RequestLeaveRetry();
                QueueFailedEarlyRestore(early);
            }
        }
    }

    private sealed record PendingOwnedEntry(GatewayZoneSession Session, ZoneOwnedEnter Entry, TaskCompletionSource<bool> Result);
    private readonly ConcurrentDictionary<ulong, PendingOwnedEntry> _ownedEntries = new();

    // Integration path remains disabled by the startup guard until recovery is implemented.
    private async Task CompleteDurableEnterAsync(ParkedEnter request, ulong charId, Guid entryAttemptId, Action onDispatchArmed)
    {
        if (_distributedAdmission)
        {
            using var unifiedDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (!await CompleteUnifiedEnterAsync(request, charId, unifiedDeadline.Token, entryAttemptId, onDispatchArmed).ConfigureAwait(false))
                LogManager.Warning("Unified entry incomplete; ownership fences retained where exposed: {0}", charId);
            return;
        }
        var client = request.Client;
        var store = _store;
        var node = _router.Find(request.ZoneId);
        var session = node?.Session;
        if (store == null || !store.SupportsDurableOwnership || store.IsFaulted || node == null || session == null || !IsOwnedExchangeLink(session))
            throw new InvalidOperationException("Durable admission unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var released = await store.LoadOwnershipAsync(charId, token).ConfigureAwait(false);
        if (released == null || released.Phase != PlayerOwnershipPhase.Released)
            throw new InvalidOperationException("Character requires ownership reconciliation or offline bootstrap.");
        if (!IsCurrentEnterClient(client, charId) || client.ZoneId != 0 || !IsOwnedExchangeLink(session)) return;
        // Protect the account before the first durable ownership mutation. A disconnect
        // or an ambiguous reservation response must not release the account claim.
        lock (client.ZoneLock)
        {
            if (!IsCurrentEnterClient(client, charId) || client.ZoneId != 0 || !IsOwnedExchangeLink(session)) return;
            if (!_retainExposedClaims || !MarkAccountExposure(client))
                throw new InvalidOperationException("Durable admission requires retained account claims.");
        }
        if (!await SetEntryDispatchAsync(entryAttemptId, charId, true).ConfigureAwait(false)) return;
        onDispatchArmed();
        var reserved = await store.ReserveDurableOwnershipAsync(released, Guid.NewGuid(), 2000, token).ConfigureAwait(false);
        if (reserved == null) throw new InvalidOperationException("Ownership reservation failed.");
        bool restoreAttempted = false;
        bool entryConfirmed = false;
        var entry = new ZoneOwnedEnter { CharId = charId, OwnershipEpoch = reserved.OwnershipEpoch, TransferId = reserved.TransferId, ClientSessionId = client.ClientSessionId, HeroId = request.HeroId };
        var pending = new PendingOwnedEntry(session, entry, new(TaskCreationOptions.RunContinuationsAsynchronously));
        bool registered = false;
        try
        {
            var active = await RestoreAndAuthorizeOwnedAsync(session, reserved, client, () => restoreAttempted = true, token).ConfigureAwait(false);
            if (active == null) throw new InvalidOperationException("Ownership activation requires reconciliation.");
            lock (client.ZoneLock)
            {
                if (!IsCurrentEnterClient(client, charId) || !ReferenceEquals(store, _store) || store.IsFaulted || !IsOwnedExchangeLink(session) || !ReferenceEquals(_router.Find(request.ZoneId), node))
                    throw new InvalidOperationException("Admission route changed after activation.");
                lock (_travelLock)
                    if (_savePending.ContainsKey(charId)) throw new InvalidOperationException("Previous save is pending.");
                if (!client.TryAssignZone(request.ZoneId)) throw new InvalidOperationException("Client already assigned.");
                if (!ZoneRouter.TryReserveSlot(node))
                {
                    client.ClearZoneIf(request.ZoneId);
                    throw new InvalidOperationException("Zone is full.");
                }
                client.SetZoneRoute(node.Seq, session);
                bool sent = false;
                try
                {
                    if (client.CharName.Length != 0 && !session.SendPacket(new ZoneCharName { CharId = charId, Name = client.CharName }))
                        throw new InvalidOperationException("Character name send failed.");
                    registered = _ownedEntries.TryAdd(charId, pending);
                    if (!registered) throw new InvalidOperationException("Owned entry already pending.");
                    sent = session.SendPacket(entry);
                    if (!sent) LogManager.Warning("Owned entry send outcome uncertain: {0}", charId);
                }
                finally
                {
                    if (!registered && !sent && client.ClearZoneIf(request.ZoneId)) ZoneRouter.ReleaseSlot(node);
                }
            }
            try
            {
                try
                {
                    entryConfirmed = await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    lock (client.ZoneLock)
                    {
                        if (!pending.Result.Task.IsCompleted && IsCurrentEnterClient(client, charId) && ReferenceEquals(client.GetZoneSession(), session) && IsOwnedExchangeLink(session))
                            session.SendPacket(entry);
                    }
                    entryConfirmed = await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException)
            {
                LogManager.Warning("Owned entry response timed out: {0}", charId);
            }
        }
        finally
        {
            lock (client.ZoneLock)
            {
                if (registered) ((ICollection<KeyValuePair<ulong, PendingOwnedEntry>>)_ownedEntries).Remove(new(charId, pending));
                if (pending.Result.Task.IsCompletedSuccessfully && pending.Result.Task.Result) entryConfirmed = true;
            }
            if (!entryConfirmed && ReferenceEquals(store, _store) && !store.IsFaulted)
            {
                try
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    if (restoreAttempted)
                    {
                        if (!await CancelStagedAsync(session, reserved, client.ClientSessionId, recovery.Token).ConfigureAwait(false))
                        {
                            LogManager.Warning("Staged ownership cancellation unconfirmed: {0}", charId);
                        }
                        else if (!_ownedBindings.RemoveCancelled(session, reserved) ||
                            !await store.ReleaseCancelledOwnershipAsync(reserved, recovery.Token).ConfigureAwait(false))
                        {
                            LogManager.Warning("Cancelled ownership requires reconciliation: {0}", charId);
                        }
                        else
                        {
                            lock (client.ZoneLock)
                            {
                                if (ReferenceEquals(client.GetZoneSession(), session) && client.ZoneSeq == node.Seq && !client.IsEnterConfirmed && client.ClearZoneIf(request.ZoneId))
                                {
                                    ZoneRouter.ReleaseSlot(node);
                                    if (IsCurrentEnterClient(client, charId)) SendEnterZoneRes(client, GatewayResult.ZoneError, request.ZoneId, 0.0f, 0.0f);
                                }
                            }
                        }
                    }
                    else if (!await store.ReleaseUndispatchedOwnershipAsync(reserved, recovery.Token).ConfigureAwait(false))
                    {
                        LogManager.Warning("Undispatched ownership requires reconciliation: {0}", charId);
                    }
                }
                catch (Exception ex)
                {
                    LogManager.Error("Undispatched ownership recovery failed: {0}", ex);
                }
            }
        }
    }

    private sealed record PendingCancel(GatewayZoneSession Session, ZoneOwnedCancel Request, TaskCompletionSource<bool> Ack);
    private readonly ConcurrentDictionary<ulong, PendingCancel> _ownedCancels = new();

    private bool HandleOwnedCancelAck(GatewayZoneSession session, ReadOnlySpan<byte> packet)
    {
        if (_distributedAdmission) return HandleUnifiedLocalCancelAck(session, packet);
        if (!_options.ExperimentalOwnershipTransfer || !IsOwnedExchangeLink(session) || !ZoneOwnedCancelAck.TryRead(packet, out var ack)) return false;
        if (!_ownedCancels.TryGetValue(ack.CharId, out var pending)) return true;
        var req = pending.Request;
        if (!ReferenceEquals(session, pending.Session) || req.OwnershipEpoch != ack.OwnershipEpoch || req.TransferId != ack.TransferId || req.ClientSessionId != ack.ClientSessionId) return false;
        pending.Ack.TrySetResult(true);
        return true;
    }

    private async Task<bool> CancelStagedAsync(GatewayZoneSession session, PlayerOwnershipSnapshot reserved, ulong clientId, CancellationToken ct)
    {
        var request = new ZoneOwnedCancel { CharId = reserved.CharId, OwnershipEpoch = reserved.OwnershipEpoch, TransferId = reserved.TransferId, ClientSessionId = clientId };
        var pending = new PendingCancel(session, request, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_ownedCancels.TryAdd(reserved.CharId, pending)) return false;
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!IsOwnedExchangeLink(session) || !session.SendPacket(request)) return false;
                var completed = await Task.WhenAny(pending.Ack.Task, Task.Delay(1000, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (completed == pending.Ack.Task) return await pending.Ack.Task.ConfigureAwait(false);
            }
            return false;
        }
        finally
        {
            ((ICollection<KeyValuePair<ulong, PendingCancel>>)_ownedCancels).Remove(new(reserved.CharId, pending));
        }
    }

    private bool HandleOwnedRestoreAck(GatewayZoneSession session, ReadOnlySpan<byte> packet)
    {
        if (!_options.ExperimentalOwnershipTransfer || !IsOwnedExchangeLink(session)) return false;
        Guid generation = Guid.Empty, reservation = Guid.Empty;
        ZoneOwnedRestoreAck ack;
        if (!(_distributedAdmission
            ? ZoneAdmissionPackets.TryReadOwnedRestoreAck(packet, out ack, out generation, out reservation)
            : ZoneOwnedRestoreAck.TryRead(packet, out ack))) return false;
        if (!_ownedExchanges.TryGetValue(ack.CharId, out var exchange)) return true; // late receipt
        if (!MatchesOwnedExchange(exchange, session, generation, reservation) ||
            Volatile.Read(ref exchange.RestoreSent) == 0 || !exchange.Restore.MatchesAck(ack)) return false;
        exchange.Restored.TrySetResult(true);
        return true;
    }

    private bool HandleOwnedActivateAck(GatewayZoneSession session, ReadOnlySpan<byte> packet)
    {
        if (!_options.ExperimentalOwnershipTransfer || !IsOwnedExchangeLink(session)) return false;
        Guid generation = Guid.Empty, reservation = Guid.Empty;
        ZoneOwnedActivateAck ack;
        if (!(_distributedAdmission
            ? ZoneAdmissionPackets.TryReadOwnedActivateAck(packet, out ack, out generation, out reservation)
            : ZoneOwnedActivateAck.TryRead(packet, out ack))) return false;
        if (!_ownedExchanges.TryGetValue(ack.CharId, out var exchange)) return true;
        if (!MatchesOwnedExchange(exchange, session, generation, reservation) || !exchange.Activate.MatchesAck(ack) || Volatile.Read(ref exchange.ActivationSent) == 0 || !exchange.Restored.Task.IsCompletedSuccessfully || !exchange.Restored.Task.Result) return false;
        exchange.Authorized.TrySetResult(true);
        return true;
    }

    private bool MatchesOwnedExchange(OwnedExchange exchange, GatewayZoneSession session, Guid generation, Guid reservation)
    {
        if (!ReferenceEquals(exchange.Session, session) || !IsOwnedExchangeLink(session)) return false;
        var admission = exchange.Admission;
        if (!_distributedAdmission) return admission == null;
        return admission != null && session.Node != null && admission.MatchesNode(session.Node) &&
            !admission.LeaveRequested && generation == admission.Generation && reservation == admission.ReservationId;
    }

    private void CancelOwnedExchanges(GatewayZoneSession session)
    {
        foreach (var exchange in _ownedExchanges.Values)
        {
            if (!ReferenceEquals(exchange.Session, session)) continue;
            exchange.Restored.TrySetResult(false);
            exchange.Authorized.TrySetResult(false);
        }
        foreach (var pending in _ownedEntries.Values)
        {
            if (ReferenceEquals(pending.Session, session))
                pending.Result.TrySetResult(false);
        }
        foreach (var pending in _ownedCancels.Values)
        {
            if (ReferenceEquals(pending.Session, session))
                pending.Ack.TrySetResult(false);
        }
    }
}
