using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Generated;
using Game.ZoneCommon;
using Game.Configuration;

namespace Game.ZoneServer;

public sealed partial class ZoneServerMain
{
    private RedisService? _admissionRedis;
    private ZoneAdmissionAuthority? _admissionAuthority;
    // Zone thread only. Retain tombstones until process exit; never reuse a reservation.
    private readonly Dictionary<Guid, AdmissionEntry> _admissionEntries = new();
    private sealed class AdmissionEntry
    {
        internal ZoneLinkSession Source = null!;
        internal ulong Session, Character;
        internal bool Claimed, Cancelled, Activated, ClaimUncertain, RecoveryInFlight;
        internal bool Unified;
        internal bool ActivationAttempted, ClaimedReservationReleased;
        internal bool DurableRemovalVerified;
        internal bool FinalRemovalFenced;
        internal ulong FinalCleanupRevision;
        internal ulong OwnershipEpoch;
        internal Guid TransferId;
        internal bool RestoreStaged, RestoreAuthorized, RestoreCancelled, RestoreValidationInFlight;
        internal ZoneAdmissionResult? PreflightResult;
        internal UnifiedClaimAttempt? UnifiedAttempt;
    }
    private bool StartAdmission(BattleZone zone)
    {
        const string file = "ZoneServer.Features.json";
        if (!FeatureJson.Flag(file, "Admission.Enabled")) return true;
        if (_options.ProductionMode || !_stagingGameplay || _authKey == null) return false;
        try
        {
            string Read(string key, string fallback) => FeatureJson.Text(file, "Admission." + key) ?? fallback;
            uint world = uint.Parse(Read("WorldId", "1"));
            _admissionRedis = new RedisService(new JobQueue());
            if (!_admissionRedis.Init(new[] { new RedisNode(1, Read("Host", "127.0.0.1"), ushort.Parse(Read("Port", "6379")), int.Parse(Read("DbIndex", "0")), Read("UserId", ""), Read("Password", "")) }, 1)) return false;
            var manager = new RedisZoneAdmissionManager(_admissionRedis, world, _options.ZoneId, _zoneGeneration);
            if (manager.InitializeEmptyAsync(checked((int)zone.Capacity)).GetAwaiter().GetResult() != ZoneAdmissionResult.Granted) return false;
            _admissionAuthority = new ZoneAdmissionAuthority(_admissionRedis, world, _options.ZoneId, _zoneGeneration);
            if (!StartUnifiedPreflight()) { StopAdmission(); return false; }
            return true;
        }
        catch (Exception ex) { LogManager.Error("[Admission] startup failed: {0}", ex.GetType().Name); return false; }
        finally { if (_admissionAuthority == null) StopAdmission(); }
    }
    private void StopAdmission()
    {
        _admissionAuthority = null;
        StopUnifiedPreflight();
        _admissionRedis?.Dispose();
        _admissionRedis = null;
    }
    private bool AdmissionLink(ZoneLinkSession source) => _authKey != null && Volatile.Read(ref source.ChallengeAnswered) != 0 && IsCurrentRegisteredLink(source);
    private bool HandleAdmissionEnter(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var authority = _admissionAuthority;
        var zone = _zone;
        if (authority == null || zone == null || !AdmissionLink(source) || !ZoneAdmissionPackets.TryReadEnter(packet, out var req, out var generation, out var id) || generation != _zoneGeneration) return false;
        byte[] copy = packet.ToArray();
        return zone.PostControl(z =>
        {
            if (!AdmissionLink(source)) return;
            // A duplicate must not race the original success with a failure response.
            // Conflicting identities are also ignored: never alter the original entry.
            if (_admissionEntries.ContainsKey(id)) return;
            if (_admissionEntries.Count >= 100000 || !zone.CanAcceptStagedEntry(req.CharId, req.ClientSessionId)) { RejectAdmission(source, req, id); return; }
            var entry = new AdmissionEntry { Source = source, Session = req.ClientSessionId, Character = req.CharId };
            _admissionEntries.Add(id, entry);
            _ = CompleteAdmissionAsync(authority, zone, copy, req, id, entry);
        });
    }
    private async Task CompleteAdmissionAsync(ZoneAdmissionAuthority authority, BattleZone zone, byte[] packet, ZoneEnterReq req, Guid id, AdmissionEntry entry)
    {
        ZoneAdmissionResult result;
        try { result = await authority.ClaimEnterAsync(packet).ConfigureAwait(false); }
        catch (Exception) { result = ZoneAdmissionResult.Unavailable; }
        zone.PostControl(z =>
        {
            if (!ReferenceEquals(_zone, zone) || !AdmissionLink(entry.Source)) return;
            if (result != ZoneAdmissionResult.Granted)
            {
                entry.Cancelled = true;
                entry.ClaimUncertain = result == ZoneAdmissionResult.Unavailable;
                RejectAdmission(entry.Source, req, id);
                if (entry.ClaimUncertain) RecoverAdmissionClaim(zone, id, entry);
                return;
            }
            entry.Claimed = true;
            if (entry.Cancelled || !zone.CanAcceptStagedEntry(entry.Character, entry.Session) || _clientRoutes.ContainsKey(entry.Session))
            { entry.Cancelled = true; RejectAdmission(entry.Source, req, id); AckAdmissionRemoval(zone, id, entry); return; }
            _clientRoutes[entry.Session] = entry.Source;
            try
            {
                var key = (entry.Source, entry.Character);
                long now = Environment.TickCount64;
                if (_incomingRestores.Remove(key, out var restore) && restore.Expires > now) zone.HandleRestore(restore.State);
                if (_incomingNames.Remove(key, out var name) && name.Expires > now) zone.HandleCharName(entry.Character, name.Name);
                zone.HandleAdmissionEnter(entry.Session, entry.Character, req.HeroId,
                    res => entry.Source.Send(ZoneAdmissionPackets.BuildEnterResponse(res, _zoneGeneration, id)));
                entry.Activated = zone.HasClientRoute(entry.Session, entry.Character);
            }
            finally
            {
                if (!zone.HasClientRoute(entry.Session, entry.Character)) { _clientRoutes.Remove(entry.Session); entry.Cancelled = true; AckAdmissionRemoval(zone, id, entry); }
            }
        });
    }
    private void RejectAdmission(ZoneLinkSession source, ZoneEnterReq req, Guid id) => source.Send(ZoneAdmissionPackets.BuildEnterResponse(new ZoneEnterRes { ClientSessionId = req.ClientSessionId, CharId = req.CharId, Success = 0, Reason = (byte)ZoneEnterResult.ZoneError }, _zoneGeneration, id));
    private bool HandleAdmissionLeave(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var zone = _zone;
        if (zone == null || !AdmissionLink(source) || !ZoneAdmissionPackets.TryReadLeave(packet, out var req, out var generation, out var id) || generation != _zoneGeneration) return false;
        return zone.PostControl(z =>
        {
            if (!AdmissionLink(source)) return;
            if (!_admissionEntries.TryGetValue(id, out var entry))
            {
                // Leave before enter: fence delayed activation, but no claim means no positive ACK.
                if (_admissionEntries.Count < 100000) _admissionEntries.Add(id, new AdmissionEntry { Source = source, Session = req.ClientSessionId, Character = req.CharId, Cancelled = true });
                return;
            }
            if (!ReferenceEquals(entry.Source, source) || entry.Session != req.ClientSessionId || entry.Character != req.CharId) return;
            if (entry.Unified)
            {
                // Fence delayed activation before removing an already active entity.
                CancelUnifiedLocal(zone, id, entry);
                if (entry.Activated && entry.Claimed && !entry.ClaimUncertain &&
                    !entry.FinalRemovalFenced && OwnsClientRoute(source, entry.Session) &&
                    zone.HasClientRoute(entry.Session, entry.Character))
                {
                    // HandleLeave retains the owned final snapshot and original link.
                    zone.HandleLeave(entry.Session, entry.Character);
                }
                return; // Only the owned final protocol can retire an activated claim.
            }
            bool wasActive = entry.Activated && !entry.Cancelled;
            entry.Cancelled = true;
            if (wasActive && entry.Claimed && OwnsClientRoute(source, entry.Session) && zone.HasClientRoute(entry.Session, entry.Character)) zone.HandleLeave(entry.Session, entry.Character);
            AckAdmissionRemoval(zone, id, entry);
            if (entry.ClaimUncertain) RecoverAdmissionClaim(zone, id, entry);
        });
    }
    // Called only on the zone control queue. Never reactivates a cancelled entry.
    private int _claimRecoveryInFlight;
    private void RecoverAdmissionClaim(BattleZone zone, Guid id, AdmissionEntry entry)
    {
        var authority = _admissionAuthority;
        if (authority == null || !entry.Cancelled || !entry.ClaimUncertain || entry.RecoveryInFlight || _claimRecoveryInFlight >= 8) return;
        entry.RecoveryInFlight = true;
        _claimRecoveryInFlight++;
        _ = VerifyCancelledClaimAsync(authority, zone, id, entry);
    }
    private async Task VerifyCancelledClaimAsync(ZoneAdmissionAuthority authority, BattleZone zone, Guid id, AdmissionEntry entry)
    {
        ZoneAdmissionResult result;
        try { result = await authority.VerifyClaimAsync(id, entry.Session, entry.Character).ConfigureAwait(false); }
        catch (Exception) { result = ZoneAdmissionResult.Unavailable; }
        zone.PostControl(z =>
        {
            _claimRecoveryInFlight--;
            entry.RecoveryInFlight = false;
            if (!ReferenceEquals(_zone, zone) || !entry.Cancelled || !AdmissionLink(entry.Source)) return;
            if (result != ZoneAdmissionResult.Granted) return; // A delayed claim may still execute.
            entry.Claimed = true;
            entry.ClaimUncertain = false;
            LogManager.Error("[Admission] recovered uncertain claim for cancelled reservation {0}", id);
            AckAdmissionRemoval(zone, id, entry);
        });
    }
    private void AckAdmissionRemoval(BattleZone zone, Guid id, AdmissionEntry entry)
    {
        if (entry.Claimed && entry.Cancelled && AdmissionLink(entry.Source) && zone.IsAdmissionRemovalVerified(entry.Session, entry.Character))
            entry.Source.Send(ZoneAdmissionPackets.BuildLeaveAck(entry.Session, entry.Character, _zoneGeneration, id));
    }
}
