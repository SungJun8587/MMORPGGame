using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Game.ZoneCommon;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Game.Server.GS03LR3.Tests")]

namespace Game.ZoneServer;

public sealed partial class BattleZone
{
    // All fields below belong to the zone thread. The completion is the only cross-thread result.
    private readonly Dictionary<ulong, (ZonePlayer Player, PlayerState State)> _shutdownSnapshots = new();
    private readonly HashSet<ulong> _shutdownConfirmed = new();
    private TaskCompletionSource<string?>? _shutdownDrain;
    private bool _shutdownUnverified;
    private long _shutdownRetryAt;
    internal bool ShutdownDraining => _shutdownDrain != null;

    // The host posts this as a FIFO control barrier after stopping new relay admission.
    // This is an interim save of the final in-memory state, NOT an unsolicited ownership release.
    internal void BeginShutdownDrain(TaskCompletionSource<string?> completion, bool admissionUnverified, bool unified)
    {
        if (!IsZoneThread() || ShutdownDraining)
        {
            completion.TrySetResult("Invalid shutdown save barrier.");
            return;
        }
        _shutdownDrain = completion;
        _shutdownUnverified = admissionUnverified || _orphanStates.Count != 0 || _restoredRecoveryIds.Count != 0 || _recoveryJournalFault;
        try
        {
            foreach (ZonePlayer player in _sessionToPlayer.Values)
            {
                if (player.IsLeaving)
                {
                    if (!_pendingFinalStates.ContainsKey(player.Id) && !_ownedFinalStates.ContainsKey(player.Id))
                        _shutdownUnverified = true;
                    continue;
                }
                // Unified admission does not authorize unsolicited interim packets on its final-only wire.
                if (player.OwnershipEpoch != 0 && (unified || !_link.SupportsVersionedInterimSave))
                {
                    _shutdownUnverified = true;
                    continue;
                }
                player.SaveDirty = true;
                PlayerState state = SnapshotOf(player);
                state.ArrivalZone = 0;
                state.Interim = true;
                player.LastSentSaveRevision = state.SaveRevision;
                player.LastSentMutationRevision = player.MutationRevision;
                if (state.OwnershipEpoch == 0)
                {
                    // Legacy has no durable save acknowledgement; make one best-effort attempt.
                    _shutdownUnverified = true;
                    TrySendShutdownSnapshot(player, state);
                    continue;
                }
                _shutdownSnapshots.Add(player.Id, (player, state));
            }
            PumpShutdownDrain();
        }
        catch (Exception ex)
        {
            completion.TrySetResult("Unable to capture shutdown snapshots: " + ex.GetType().Name);
        }
    }

    // The same immutable payload and revision are retried; no racing revision increments.
    private void TrySendShutdownSnapshot(ZonePlayer player, PlayerState state)
    {
        if (player.IsLeaving || !HasClientRoute(player.ClientSessionId, player.Id)) return;
        if (player.TransferId != Guid.Empty)
        {
            var owned = new ZoneOwnedSave { State = state, TransferId = player.TransferId, Release = false };
            Span<byte> packet = stackalloc byte[ZoneOwnedSave.PacketSize];
            owned.Write(packet);
            _link.TrySendClientState(player.ClientSessionId, packet);
        }
        else
            _link.TrySendState(player.ClientSessionId, new ZoneStateSave { State = state });
    }

    // Called only after the existing exact ACK/epoch/revision/mutation/route checks.
    private void ConfirmShutdownSnapshot(ZonePlayer player)
    {
        if (_shutdownSnapshots.TryGetValue(player.Id, out var pending) &&
            ReferenceEquals(pending.Player, player) && pending.State.SaveRevision == player.SaveRevision &&
            pending.State.OwnershipEpoch == player.OwnershipEpoch)
        {
            _shutdownSnapshots.Remove(player.Id);
            _shutdownConfirmed.Add(player.Id);
        }
    }

    // The existing final ACK handlers have already verified the exact pending final.
    private void ConfirmShutdownFinal(ulong charId)
        => _shutdownSnapshots.Remove(charId);

    private void PumpShutdownDrain()
    {
        var completion = _shutdownDrain;
        if (completion == null || completion.Task.IsCompleted) return;
        if (_orphanStates.Count != 0 || _restoredRecoveryIds.Count != 0 || _recoveryJournalFault) _shutdownUnverified = true;
        try
        {
            long now = Environment.TickCount64;
            if (now >= _shutdownRetryAt)
            {
                _shutdownRetryAt = now + 2_000;
                RetryFinalStates();
                foreach (var pending in _shutdownSnapshots.Values)
                    TrySendShutdownSnapshot(pending.Player, pending.State);
            }
            if (_shutdownSnapshots.Count == 0 && _pendingFinalStates.Count == 0 && _ownedFinalStates.Count == 0)
                completion.TrySetResult(_shutdownUnverified
                    ? "Shutdown contains legacy/orphan/admission state without a verifiable durable ACK."
                    : null);
        }
        catch (Exception ex)
        {
            completion.TrySetResult("Shutdown save retry failed: " + ex.GetType().Name);
        }
    }
}
