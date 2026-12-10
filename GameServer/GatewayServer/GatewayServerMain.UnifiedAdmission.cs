using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Game.ZoneCommon;
using Game.Generated;

namespace Game.GatewayServer;

public sealed partial class GatewayServerMain
{
    private sealed record UnifiedPending(AdmissionOwnershipBinding Binding, ZoneOwnedEnter Entry)
    {
        internal readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly ConcurrentDictionary<ulong, UnifiedPending> _unifiedEntries = new();

    // Staging helper only. Do not call from live admission until Zone claim,
    // cancellation and final receipt recovery support the unified protocol.
    // Caller holds client.ZoneLock and owns the per-character enter attempt.
    private byte[]? PrepareUnifiedAdmission(GatewayClientSession client,
        ZoneAdmissionBinding admission, OwnedSessionBinding owned, ZoneOwnedEnter entry)
    {
        var source = owned.Session;
        if (!_distributedAdmission || !_options.ExperimentalOwnershipTransfer ||
            !IsCurrentEnterClient(client, entry.CharId) || !_ownedBindings.IsCurrent(owned) ||
            !ReferenceEquals(owned.AccountClient, client) || !IsOwnedExchangeLink(source) ||
            !ReferenceEquals(client.GetZoneSession(), source) || client.ZoneId != admission.ZoneId ||
            source.Node == null || client.ZoneSeq != source.Node.Seq || !admission.MatchesNode(source.Node) ||
            _unifiedEntries.ContainsKey(entry.CharId)) return null;
        lock (_travelLock)
        {
            if (_savePending.ContainsKey(entry.CharId) || _finalSources.ContainsKey(entry.CharId) ||
                !_earlyUnifiedRestores.TryGetValue(admission.ReservationId, out var early) ||
                !ReferenceEquals(early.Client, client) || !ReferenceEquals(early.Source, source) ||
                !ReferenceEquals(early.Admission, admission) || early.Reserved != owned.Ownership ||
                System.Threading.Volatile.Read(ref early.SendAttempted) != 1 ||
                !_admissionCharacters.TryGetValue(entry.CharId, out var byChar) || !ReferenceEquals(byChar, admission) ||
                !_admissionBindings.TryGetValue(admission.ReservationId, out var byId) || !ReferenceEquals(byId, admission)) return null;

            var correlation = AdmissionOwnershipBinding.TryCreate(admission, owned);
            if (correlation == null || !correlation.MatchesEntry(entry)) return null;
            var pending = new UnifiedPending(correlation, entry);
            if (!_unifiedEntries.TryAdd(entry.CharId, pending)) return null;
            bool promoted = false;
            try
            {
                var packet = admission.PrepareOwnedEnter(entry, owned);
                if (packet == null || !_ownedBindings.IsCurrent(owned) || admission.LeaveRequested) return null;
                if (!((ICollection<KeyValuePair<Guid, EarlyUnifiedRestore>>)_earlyUnifiedRestores)
                    .Remove(new(admission.ReservationId, early))) return null;
                promoted = true;
                return packet;
            }
            finally
            {
                // Keep the early fence on any failed handoff. Never release a reservation here.
                if (!promoted)
                {
                    // No entry packet has escaped this method. Keep exactly one
                    // recovery owner: the early restore, not the provisional entry.
                    admission.RequestLeaveRetry();
                    pending.Result.TrySetResult(false);
                    ((ICollection<KeyValuePair<ulong, UnifiedPending>>)_unifiedEntries)
                        .Remove(new(entry.CharId, pending));
                }
            }
        }
    }

    // The live startup guard remains in force. Confirmation never releases ownership.
    private bool HandleUnifiedEntryConfirmation(GatewayZoneSession source, ReadOnlySpan<byte> packet)
    {
        if (!ZoneAdmissionPackets.TryReadOwnedEnterAck(packet, out var ack, out _, out _)) return false;
        var client = FindClient(ack.Entry.ClientSessionId);
        if (client == null) return true;
        lock (client.ZoneLock)
        {
            if (!MatchesUnifiedAdmissionAck(source, packet) || client.IsEnterConfirmed) return true;
            if (!_unifiedEntries.TryGetValue(ack.Entry.CharId, out var pending)) return true;
            if (pending.Result.Task.IsCompleted) return true;
            if (ack.Success == 0)
            {
                QueueUnifiedCancellation(pending.Binding);
                pending.Result.TrySetResult(false);
                return true;
            }
            client.SetEnterConfirmed(true);
            pending.Result.TrySetResult(true);
            SendEnterZoneRes(client, GatewayResult.Ok, source.ZoneId, ack.SpawnX, ack.SpawnY);
        }
        return true;
    }

    // Validation only; does not confirm entry or release either barrier.
    private bool MatchesUnifiedAdmissionAck(GatewayZoneSession source, ReadOnlySpan<byte> packet)
    {
        if (!ZoneAdmissionPackets.TryReadOwnedEnterAck(packet, out var ack, out var generation, out var reservation)) return false;
        var client = FindClient(ack.Entry.ClientSessionId);
        if (client == null) return false;
        lock (client.ZoneLock)
        {
            if (!_unifiedEntries.TryGetValue(ack.Entry.CharId, out var pending)) return false;
            var binding = pending.Binding;
            return IsCurrentEnterClient(client, binding.Character) && IsOwnedExchangeLink(source) &&
                ReferenceEquals(client.GetZoneSession(), source) && client.ZoneId == binding.ZoneId &&
                source.Node != null && client.ZoneSeq == source.Node.Seq &&
                _ownedBindings.IsCurrent(binding.Owned) &&
                _admissionCharacters.TryGetValue(binding.Character, out var byChar) && ReferenceEquals(byChar, binding.Admission) &&
                _admissionBindings.TryGetValue(reservation, out var byId) && ReferenceEquals(byId, binding.Admission) &&
                binding.MatchesEntryAck(source, pending.Entry, ack, generation, reservation);
        }
    }
}
