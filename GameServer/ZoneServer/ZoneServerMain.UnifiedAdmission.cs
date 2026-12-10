using System;
using System.Threading;
using System.Threading.Tasks;
using Core.Redis;
using Core.Util;
using Game.Configuration;
using Game.Persistence;
using Game.ZoneCommon;

namespace Game.ZoneServer;

public sealed partial class ZoneServerMain
{
    private IDurablePlayerOwnershipStore? _unifiedStore;
    private int _unifiedPreflightInFlight;
    private bool _unifiedClaimStaging;
    private bool _unifiedActivationStaging;

    private bool StartUnifiedPreflight()
    {
        if (!FeatureJson.Flag("ZoneServer.Features.json", "Admission.EnableOwnershipPreflight")) return true;
#if USE_MYSQL
        string? cs = FeatureJson.Text("ZoneServer.Features.json", "Admission.OwnershipConnectionString");
        if (string.IsNullOrWhiteSpace(cs)) return false;
        _unifiedStore = new Game.Persistence.MySql.MySqlPlayerStore(cs);
        _unifiedClaimStaging = FeatureJson.Flag("ZoneServer.Features.json", "Admission.EnableClaimStaging");
        _unifiedActivationStaging = _unifiedClaimStaging && FeatureJson.Flag("ZoneServer.Features.json", "Admission.EnableActivationStaging");
        return true;
#else
        return false;
#endif
    }

    private void StopUnifiedPreflight()
    {
        _unifiedActivationStaging = false;
        _unifiedClaimStaging = false;
        var store = Interlocked.Exchange(ref _unifiedStore, null);
        (store as IDisposable)?.Dispose();
    }

    private bool HandleUnifiedOwnedEnter(ZoneLinkSession source, ReadOnlySpan<byte> packet)
    {
        var authority = _admissionAuthority;
        var store = Volatile.Read(ref _unifiedStore);
        var zone = _zone;
        if (authority == null || store == null || zone == null || !AdmissionLink(source) ||
            !ZoneAdmissionPackets.TryReadOwnedEnter(packet, out var request, out var generation, out var reservation) ||
            generation != _zoneGeneration || reservation == Guid.Empty || request.ClientSessionId == 0 ||
            request.CharId == 0 || request.OwnershipEpoch == 0 || request.TransferId == Guid.Empty) return false;
        byte[] copy = packet.ToArray();
        return zone.PostControl(z =>
        {
            if (!ReferenceEquals(_zone, zone) || !AdmissionLink(source) ||
                !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority) ||
                
                Volatile.Read(ref _unifiedPreflightInFlight) >= 8) return;
            if (!_admissionEntries.TryGetValue(reservation, out var entry) ||
                !MatchesUnifiedRestore(entry, source, request.CharId, request.OwnershipEpoch, request.TransferId) ||
                entry.Cancelled || !entry.RestoreAuthorized || entry.Session != request.ClientSessionId) return;
            if (entry.UnifiedAttempt != null)
            {
                if (_unifiedActivationStaging && entry.Activated && entry.UnifiedAttempt.MatchesPacket(copy))
                    TryActivateUnifiedEntry(zone, source, request, generation, reservation, entry);
                return;
            }
            entry.UnifiedAttempt = new UnifiedClaimAttempt(authority, copy);
            Interlocked.Increment(ref _unifiedPreflightInFlight);
            _ = RunUnifiedPreflightAsync(store, authority, zone, source, copy, reservation, entry);
        });
    }

    private async Task RunUnifiedPreflightAsync(IDurablePlayerOwnershipStore store, ZoneAdmissionAuthority authority,
        BattleZone zone, ZoneLinkSession source, byte[] packet, Guid reservation, AdmissionEntry entry)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ZoneAdmissionResult result;
            try
            {
                result = await UnifiedOwnershipPreflight.VerifyAsync(store, authority, packet, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                result = ZoneAdmissionResult.Unavailable;
            }
            zone.PostControl(z =>
            {
                if (!ReferenceEquals(_zone, zone) || !AdmissionLink(source) ||
                    !ReferenceEquals(_unifiedStore, store) || !ReferenceEquals(_admissionAuthority, authority)) return;
                if (!_admissionEntries.TryGetValue(reservation, out var current) ||
                    !ReferenceEquals(current, entry) || entry.Cancelled || !entry.Unified ||
                    entry.UnifiedAttempt == null || entry.UnifiedAttempt.IsCancelled) return;
                entry.PreflightResult = result;
                if (result == ZoneAdmissionResult.Granted && _unifiedClaimStaging)
                    TryStartUnifiedClaim(store, authority, zone, source, packet, reservation, entry);
                // Never activate or acknowledge removal in claim staging.
                LogThrottle.Warning("zone.unified-preflight-result", 5000,
                    "[Admission] unified preflight result={0}; activation disabled.", result);
            });
        }
        catch (Exception ex)
        {
            LogThrottle.Warning("zone.unified-preflight-error", 5000,
                "[Admission] unified preflight failed: {0}", ex.GetType().Name);
        }
        finally { Interlocked.Decrement(ref _unifiedPreflightInFlight); }
    }
}
