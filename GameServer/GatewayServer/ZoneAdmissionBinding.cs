using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Game.ZoneCommon;
using Game.Generated;

namespace Game.GatewayServer;

// Experimental adapter: no packet handlers call this until Zone authority is wired.
// One binding per admission attempt. Never derive generation from ZoneNode.Seq.
internal sealed class ZoneAdmissionBinding
{
    private readonly RedisZoneAdmissionManager _manager;
    private readonly ZoneRouter _router;
    private readonly ZoneNode _node;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private enum State { New, Pending, CommitUncertain, Active, Exposed, Closed }
    private volatile State _state;
    private volatile bool _unified;
    internal bool IsUnified => _unified;
    internal bool IsClosed => _state == State.Closed;
    private readonly long _createdAt = Environment.TickCount64;
    private long _leaveRequestedAt;
    internal string DiagnosticState => _state.ToString();
    internal bool LeaveRequested => Volatile.Read(ref _leaveRequested) != 0;
    internal bool RecoveryRunning => Volatile.Read(ref _recoveryRunning) != 0;
    internal bool CurrentZone => IsCurrent();
    internal long AgeMs(long now) => Math.Max(0, now - _createdAt);
    internal long LeaveAgeMs(long now)
    {
        long start = Volatile.Read(ref _leaveRequestedAt);
        return start == 0 ? 0 : Math.Max(0, now - start);
    }
    internal Guid ReservationId { get; } = Guid.NewGuid();
    internal Guid Generation { get; }
    internal uint WorldId { get; }
    internal uint ZoneId => _node.ZoneId;
    internal bool MatchesOwnershipSource(GatewayZoneSession source) =>
        _state == State.Exposed && source.IsAuthenticated &&
        ReferenceEquals(source, _node.Session) && IsCurrent();
    private ulong _sessionId, _charId;
    private int _leaveRequested;
    private long _nextLeaveRetry;
    private int _retryDelay = 5000;
    private int _recoveryRunning;
    private long _enterDeadline;
    internal ulong SessionId => _sessionId;
    internal bool IsEnterTimedOut(long now) =>
        EnterDeadlineExpired(now);
    private bool EnterDeadlineExpired(long now)
    {
        long deadline = Volatile.Read(ref _enterDeadline);
        return deadline != 0 && now >= deadline;
    }
    internal void ClearEnterDeadline() => Volatile.Write(ref _enterDeadline, 0L);
    internal void RequestLeaveRetry()
    {
        ClearEnterDeadline();
        Interlocked.CompareExchange(ref _leaveRequestedAt, Environment.TickCount64, 0);
        Volatile.Write(ref _leaveRequested, 1);
    }
    // Maintenance thread only. Never retarget a replacement Zone connection.
    internal bool RetryLeave(long now)
    {
        if (Volatile.Read(ref _leaveRequested) == 0 || now < _nextLeaveRetry  ) return false;
        _nextLeaveRetry = now + _retryDelay;
        _retryDelay = Math.Min(_retryDelay * 2, 60000);
        var packet = BuildLeave(_node.Session, new ZoneLeaveReq { ClientSessionId = _sessionId, CharId = _charId });
        if (packet != null && IsCurrent() && _node.Session.IsAuthenticated) _node.Session.Send(packet);
        return true;
    }

    // Only after leave intent. Redis atomically rejects any activation winner.
    internal bool TryStartRecovery() => Volatile.Read(ref _leaveRequested) != 0 &&
        Interlocked.CompareExchange(ref _recoveryRunning, 1, 0) == 0;
    internal void EndRecovery() => Volatile.Write(ref _recoveryRunning, 0);
    internal async Task<ZoneAdmissionResult> RecoverUnclaimedLeaveAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_unified) return ZoneAdmissionResult.Rejected;
            if (_state == State.Closed) return ZoneAdmissionResult.Granted;
            if (_state != State.Exposed || Volatile.Read(ref _leaveRequested) == 0)
                return ZoneAdmissionResult.Rejected;
            var result = await _manager.ReleaseAsync(ReservationId).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Closed;
            return result;
        }
        finally { _gate.Release(); }
    }

    // Record immutable identity before any network send, including uncertain sends.
    internal byte[]? PrepareEnter(ZoneEnterReq request)
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            if (_state != State.Active || !IsCurrent() || !_node.Session.IsAuthenticated) return null;
            var packet = ZoneAdmissionPackets.BuildEnter(request, Generation, ReservationId);
            _sessionId = request.ClientSessionId;
            _charId = request.CharId;
            _state = State.Exposed;
            Volatile.Write(ref _enterDeadline, Environment.TickCount64 + 15000);
            return packet;
        }
        finally { _gate.Release(); }
    }

    // Prepare only: caller must register both indexes before any network send.
    // Once exposed, even an uncertain send requires the normal fenced recovery.
    // Restore itself exposes the reservation, before any OwnedSessionBinding exists.
    internal bool TryFenceEarlyUnifiedRestore(ulong session, ulong character)
    {
        if (!_gate.Wait(0)) return false;
        try
        {
            if (_state != State.Active || LeaveRequested || !IsCurrent() ||
                !_node.Session.IsAuthenticated || session == 0 || character == 0) return false;
            _sessionId = session;
            _charId = character;
            _unified = true;
            _state = State.Exposed;
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool _ownedEnterPrepared;

    internal byte[]? PrepareOwnedEnter(ZoneOwnedEnter request, OwnedSessionBinding owned)
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            var client = owned.AccountClient;
            if (_state != State.Exposed || !_unified || _ownedEnterPrepared ||
                _sessionId != request.ClientSessionId || _charId != request.CharId || LeaveRequested || !IsCurrent() ||
                !_node.Session.IsAuthenticated || !ReferenceEquals(owned.Session, _node.Session) ||
                client == null || request.ClientSessionId == 0 || request.CharId == 0 ||
                client.ClientSessionId != request.ClientSessionId || client.CharId != request.CharId ||
                owned.Ownership.CharId != request.CharId ||
                owned.Ownership.OwnershipEpoch != request.OwnershipEpoch ||
                owned.Ownership.TransferId != request.TransferId) return null;
            var packet = ZoneAdmissionPackets.BuildOwnedEnter(request, Generation, ReservationId);
            _ownedEnterPrepared = true;
            _sessionId = request.ClientSessionId;
            _charId = request.CharId;
            _state = State.Exposed;
            Volatile.Write(ref _enterDeadline, Environment.TickCount64 + 15000);
            return packet;
        }
        finally { _gate.Release(); }
    }

    internal ZoneAdmissionBinding(IRedisCommandSender sender, ZoneRouter router,
        ZoneNode node, uint worldId, Guid authoritativeGeneration)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _node = node ?? throw new ArgumentNullException(nameof(node));
        if (authoritativeGeneration == Guid.Empty || node.Generation != authoritativeGeneration)
            throw new ArgumentException("Registered Zone generation required", nameof(authoritativeGeneration));
        Generation = authoritativeGeneration;
        WorldId = worldId;
        _manager = new RedisZoneAdmissionManager(sender, worldId, node.ZoneId, Generation);
    }

    internal bool MatchesNode(ZoneNode node) => ReferenceEquals(node, _node) && IsCurrent();
    internal ulong Character => _charId;
    internal bool MatchesResponse(GatewayZoneSession source, ZoneEnterRes response, Guid generation, Guid reservation) =>
        source.IsAuthenticated && ReferenceEquals(source, _node.Session) && IsCurrent()
        && generation == Generation && reservation == ReservationId
        && response.ClientSessionId == _sessionId && response.CharId == _charId;
    internal byte[]? BuildLeave(GatewayZoneSession source, ZoneLeaveReq req) =>
        ReferenceEquals(source, _node.Session) && req.ClientSessionId == _sessionId && req.CharId == _charId
            ? ZoneAdmissionPackets.BuildLeave(req, Generation, ReservationId) : null;

    private bool IsCurrent() => _node.Session.IsConnected &&
        ReferenceEquals(_router.Find(_node.ZoneId), _node);

    internal async Task<ZoneAdmissionResult> ReserveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != State.New || !IsCurrent()) return ZoneAdmissionResult.Rejected;
            // Mark before sending: a lost reply may still have created a reservation.
            _state = State.Pending;
            var result = await _manager.ReserveAsync(ReservationId, ct: ct).ConfigureAwait(false);
            return IsCurrent() ? result : ZoneAdmissionResult.Unavailable;
        }
        finally { _gate.Release(); }
    }

    // Must run BEFORE any activation message is sent to Zone.
    internal async Task<ZoneAdmissionResult> CommitBeforeActivationAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != State.Pending || !IsCurrent()) return ZoneAdmissionResult.Rejected;
            _state = State.CommitUncertain;
            var result = await _manager.CommitAsync(ReservationId, ct).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Active;
            return IsCurrent() ? result : ZoneAdmissionResult.Unavailable;
        }
        finally { _gate.Release(); }
    }

    // Only before commit was attempted. Pending TTL is the fallback on failure.
    internal async Task<ZoneAdmissionResult> CancelBeforeCommitAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != State.Pending) return ZoneAdmissionResult.Rejected;
            var result = await _manager.CancelAsync(ReservationId, ct).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Closed;
            return result;
        }
        finally { _gate.Release(); }
    }

    // Only for an admission that has never been sent to Zone. Redis also rejects a claimed reservation.
    internal async Task<ZoneAdmissionResult> ReleaseUnclaimedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state != State.Active && _state != State.CommitUncertain)
                return ZoneAdmissionResult.Rejected;
            var result = await _manager.ReleaseAsync(ReservationId, ct).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Closed;
            return result;
        }
        finally { _gate.Release(); }
    }

    // Only the unified coordinator may call this after exact local proof and durable release.
    internal async Task<ZoneAdmissionResult> ReleaseUnifiedCancelledAsync(CancellationToken ct, bool localProof = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_unified || !LeaveRequested) return ZoneAdmissionResult.Rejected;
            if (_state == State.Closed) return ZoneAdmissionResult.Granted;
            if (_state != State.Exposed) return ZoneAdmissionResult.Rejected;
            var result = await _manager.ReleaseAsync(ReservationId, ct).ConfigureAwait(false);
            // Only a verified local cancellation proof permits claimed removal.
            if (result == ZoneAdmissionResult.Rejected && localProof && _sessionId != 0 && _charId != 0)
                result = await _manager.ReleaseRemovedAsync(ReservationId, _sessionId, _charId, ct).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Closed;
            return result;
        }
        finally { _gate.Release(); }
    }

    // Final wire is emitted only after Zone removal and a sticky activation fence.
    // Keep Exposed until final retirement is wired: exact Redis release is idempotent.
    internal async Task<ZoneAdmissionResult> ReleaseUnifiedFinalAsync(
        GatewayZoneSession source, ulong session, ulong character, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_unified || !LeaveRequested || !MatchesOwnershipSource(source) ||
                session == 0 || character == 0 || session != _sessionId || character != _charId)
                return ZoneAdmissionResult.Rejected;
            return await _manager.ReleaseRemovedAsync(ReservationId, session, character, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    // Caller must authenticate source and establish that Zone fenced all delayed activation
    // before emitting the positive ACK. Expected identities come from the original admission.
    internal async Task<ZoneAdmissionResult> ReleaseAfterVerifiedRemovalAsync(
        GatewayZoneSession source, ReadOnlyMemory<byte> ack, CancellationToken ct = default)
    {
        if (!ReferenceEquals(source, _node.Session) || !IsCurrent() ||
            !ZoneAdmissionPackets.TryReadLeaveAck(ack.Span, out ulong session, out ulong character,
                out Guid generation, out Guid reservation) || generation != Generation || reservation != ReservationId)
            return ZoneAdmissionResult.Rejected;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsCurrent() || !source.IsAuthenticated || session != _sessionId || character != _charId) return ZoneAdmissionResult.Rejected;
            if (_unified) return ZoneAdmissionResult.Rejected;
            if (_state == State.Closed) return ZoneAdmissionResult.Granted;
            if (_state != State.Exposed)
                return ZoneAdmissionResult.Rejected;
            var result = await _manager.ReleaseRemovedAsync(ReservationId, session, character, ct).ConfigureAwait(false);
            if (result == ZoneAdmissionResult.Granted) _state = State.Closed;
            return result;
        }
        finally { _gate.Release(); }
    }
}
