using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.Threading;
using Core.Redis;
using Core.Util;
using Game.ZoneCommon;
using Game.Generated;
using Game.Configuration;
using System.Collections.Generic;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    // Retain across client disconnect. No automatic release on timeout.
    private readonly ConcurrentDictionary<Guid, ZoneAdmissionBinding> _admissionBindings = new();

    private bool _distributedAdmission;
    private uint _admissionWorld;
    private readonly ConcurrentDictionary<ulong, ZoneAdmissionBinding> _admissionCharacters = new();

    private bool ConfigureAdmission(bool production)
    {
        const string file = "GatewayServer.Features.json";
        _distributedAdmission = FeatureJson.Flag(file, "World.EnableRedisAdmission");
        return !_distributedAdmission || (!production && _redisStartupGuard != null && _zoneAuthKey != null &&
            uint.TryParse(FeatureJson.Text(file, "StartupGuard.WorldId"), out _admissionWorld) && _admissionWorld != 0);
    }

    private async Task<ZoneAdmissionBinding?> ReserveAdmissionAsync(GatewayClientSession client, uint zoneId, ulong character)
    {
        var node = _router.Find(zoneId);
        var guard = _redisStartupGuard;
        if (guard == null || node == null || node.Generation == Guid.Empty || !node.Session.IsAuthenticated ||
            client.ZoneId != 0 || _admissionCharacters.ContainsKey(character)) return null;
        var binding = new ZoneAdmissionBinding(guard.Redis, _router, node, _admissionWorld, node.Generation);
        if (await binding.ReserveAsync().ConfigureAwait(false) != ZoneAdmissionResult.Granted)
        { await binding.CancelBeforeCommitAsync().ConfigureAwait(false); return null; }
        if (await binding.CommitBeforeActivationAsync().ConfigureAwait(false) != ZoneAdmissionResult.Granted)
        { await binding.ReleaseUnclaimedAsync().ConfigureAwait(false); return null; }
        return binding;
    }

    private bool SendAdmissionEnter(ZoneAdmissionBinding binding, GatewayZoneSession source, ZoneEnterReq req)
    {
        if (!_admissionCharacters.TryAdd(req.CharId, binding)) return false;
        if (!TrackAdmission(binding))
        { _admissionCharacters.TryRemove(req.CharId, out _); return false; }
        var packet = binding.PrepareEnter(req);
        if (packet == null)
        { _admissionBindings.TryRemove(binding.ReservationId, out _); _admissionCharacters.TryRemove(req.CharId, out _); return false; }
        if (source.Send(packet)) return true;
        // Uncertain send: retain both indexes and attempt to fence activation.
        SendAdmissionLeave(source, new ZoneLeaveReq { ClientSessionId = req.ClientSessionId, CharId = req.CharId });
        return false;
    }

    private bool SendAdmissionLeave(GatewayZoneSession source, ZoneLeaveReq req)
    {
        if (!_admissionCharacters.TryGetValue(req.CharId, out var binding)) return false;
        var packet = binding.BuildLeave(source, req);
        if (packet == null) return false;
        binding.RequestLeaveRetry();
        return source.Send(packet);
    }

    // Called under ZoneLock before clearing the route, including lost links.
    // An unversioned snapshot is not durable proof; keep this barrier fail-closed.
    private void FenceAdmissionSave(GatewayClientSession client, GatewayZoneSession? source)
    {
        if (client.CharId == 0) return;
        lock (_travelLock)
        {
            if (!_savePending.ContainsKey(client.CharId))
            {
                _savePending[client.CharId] = TimeUtil.MonotonicNowMillis() + SaveWaitMs;
                if (source != null) _finalSources[client.CharId] = source;
            }
        }
        if (_admissionCharacters.TryGetValue(client.CharId, out var binding) &&
            binding.SessionId == client.ClientSessionId) binding.RequestLeaveRetry();
    }

    // Only release a parked entry after both independent barriers are gone.
    // Never acquire ZoneLock or start an entry while holding _travelLock.
    private void CheckAdmissionTravel(long now)
    {
        var ready = new List<ParkedEnter>();
        var expired = new List<ParkedEnter>();
        lock (_travelLock)
        {
            var remove = new List<ulong>();
            foreach (var pair in _parkedEnters)
            {
                if (pair.Value.AdmissionDeadline <= now)
                    expired.Add(pair.Value);
                else if (!_savePending.ContainsKey(pair.Key) && !_admissionCharacters.ContainsKey(pair.Key))
                    ready.Add(pair.Value);
                else continue;
                remove.Add(pair.Key);
            }
            foreach (ulong id in remove) _parkedEnters.Remove(id);
        }
        foreach (var request in expired)
            if (IsCurrentEnterClient(request.Client, request.Client.CharId))
                SendEnterZoneRes(request.Client, GatewayResult.ZoneError, request.ZoneId, 0, 0);
        foreach (var request in ready) RunParkedEnter(request);
    }

    private int _admissionRecoveryInFlight;
    private void RetryAdmissionLeaves()
    {
        long now = Environment.TickCount64;
        int budget = 32;
        ReportAdmissionDiagnostics(now);
        RetryUnifiedCancellations(now);
        RetryUnifiedFinalAcks(now);
        RetryUnifiedFinalRetirement();
        foreach (var binding in _admissionBindings.Values)
        {
            try
            {
                if (binding.IsUnified)
                {
                    // Retry only the leave wire for a fenced final-save route.
                    // Never run the ordinary unclaimed Redis recovery for unified entries.
                    if (budget > 0 && binding.LeaveRequested)
                    {
                        bool finalPending;
                        lock (_travelLock)
                            finalPending = _savePending.ContainsKey(binding.Character) &&
                                _finalSources.TryGetValue(binding.Character, out var source) &&
                                binding.MatchesOwnershipSource(source) &&
                                _unifiedEntries.TryGetValue(binding.Character, out var pending) &&
                                ReferenceEquals(pending.Binding.Admission, binding);
                        if (finalPending && binding.RetryLeave(now))
                        {
                            budget--;
                            Interlocked.Increment(ref _admissionRetryAttempts);
                        }
                    }
                    continue;
                }
                if (binding.IsEnterTimedOut(now)) ExpireAdmissionEnter(binding, now);
                if (budget <= 0 || Volatile.Read(ref _admissionRecoveryInFlight) >= 8) continue;
                if (!binding.RetryLeave(now)) continue;
                budget--;
                Interlocked.Increment(ref _admissionRetryAttempts);
                if (binding.TryStartRecovery())
                {
                    Interlocked.Increment(ref _admissionRecoveryInFlight);
                    _ = RecoverUnclaimedLeaveAsync(binding);
                }
            }
            catch (Exception ex) { LogThrottle.Warning("gw.admission-retry", 5000, "[GatewayServerMain] admission leave retry failed: {0}", ex.GetType().Name); }
        }
    }

    private async Task RecoverUnclaimedLeaveAsync(ZoneAdmissionBinding binding)
    {
        try
        {
            var result = await binding.RecoverUnclaimedLeaveAsync().ConfigureAwait(false);
            CountAdmissionRecovery(result);
            if (result == ZoneAdmissionResult.Granted)
            {
                _admissionBindings.TryRemove(binding.ReservationId, out _);
                _admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(binding.Character, binding));
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _admissionRecoveryExceptions);
            LogThrottle.Warning("gw.admission-recovery", 5000, "[GatewayServerMain] admission recovery failed: {0}", ex.GetType().Name);
        }
        finally
        {
            binding.EndRecovery();
            Interlocked.Decrement(ref _admissionRecoveryInFlight);
        }
    }

    // Serialize timeout with the normal response and disconnect paths.
    private void ExpireAdmissionEnter(ZoneAdmissionBinding binding, long now)
    {
        var client = FindClient(binding.SessionId);
        if (client == null) { binding.RequestLeaveRetry(); return; }
        lock (client.ZoneLock)
        {
            if (!binding.IsEnterTimedOut(now)) return;
            if (!_admissionCharacters.TryGetValue(binding.Character, out var current) ||
                !ReferenceEquals(current, binding) || client.CharId != binding.Character ||
                client.IsEnterConfirmed || client.ZoneId == 0)
            { binding.ClearEnterDeadline(); return; }
            binding.RequestLeaveRetry();
            uint zoneId = DetachFromZone(client);
            if (zoneId != 0)
                SendEnterZoneRes(client, GatewayResult.ZoneError, zoneId, 0, 0);
        }
    }

    internal bool TrackAdmission(ZoneAdmissionBinding binding) =>
        _admissionBindings.TryAdd(binding.ReservationId, binding);

    private bool HandleAdmissionLeaveAck(GatewayZoneSession source, ReadOnlySpan<byte> packet)
    {
        if (_zoneAuthKey == null || !source.IsAuthenticated ||
            !ZoneAdmissionPackets.TryReadLeaveAck(packet, out _, out _, out _, out Guid reservation)) return false;
        if (!_admissionBindings.TryGetValue(reservation, out var binding)) return true;
        if (binding.IsUnified) return false;
        _ = CompleteAdmissionLeaveAsync(source, binding, packet.ToArray());
        return true;
    }

    private async Task CompleteAdmissionLeaveAsync(GatewayZoneSession source, ZoneAdmissionBinding binding, byte[] packet)
    {
        try
        {
            var result = await binding.ReleaseAfterVerifiedRemovalAsync(source, packet).ConfigureAwait(false);
            CountAdmissionRecovery(result);
            if (result == ZoneAdmissionResult.Granted)
                {
                _admissionBindings.TryRemove(binding.ReservationId, out _);
                _admissionCharacters.TryRemove(new KeyValuePair<ulong, ZoneAdmissionBinding>(binding.Character, binding));
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _admissionRecoveryExceptions);
            LogThrottle.Warning("gw.admission-release", 1000, "[GatewayServerMain] admission release failed: {0}", ex.GetType().Name);
        }
    }
}
