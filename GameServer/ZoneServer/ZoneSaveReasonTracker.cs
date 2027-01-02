using System;
using System.Collections.Generic;
using Core.EventLog;
using Game.ZoneCommon;

namespace Game.ZoneServer;

// Zone-thread only; each snapshot closes the window, even if transport subsequently fails.
// A skipped save will not match the gateway's actual preceding revision.
internal sealed class ZoneSaveReasonTracker
{
    private SaveAssetAmount[]? before;
    private ulong epoch, revision;
    private readonly List<SaveReasonAction> actions = new();
    private int deltas;
    private bool invalid;

    public void Record(Guid correlation, GameplayObservation observation)
    {
        if (observation.Assets.Length == 0 || before == null || invalid) return;
        if (observation.OwnershipEpoch != epoch || observation.SaveRevisionBefore != revision ||
            observation.SaveRevisionAfter != revision || actions.Count >= SaveReasonEvidence.MaxActions ||
            observation.Assets.Length > SaveReasonEvidence.MaxDeltas - deltas)
        { Invalidate(); return; }
        actions.Add(new(correlation, observation.Reason, observation.Outcome, observation.ReferenceId, observation.Assets));
        deltas += observation.Assets.Length;
    }
    public void Invalidate() { invalid = true; actions.Clear(); deltas = 0; }
    public SaveReasonEvidence? Capture(PlayerState state)
    {
        var after = SaveReasonEvidence.Snapshot(state.Wallet, state.Items);
        SaveReasonEvidence? candidate = null;
        if (!invalid && before != null && epoch == state.OwnershipEpoch && revision != 0 &&
            state.SaveRevision > revision && actions.Count != 0)
        {
            var proposed = new SaveReasonEvidence(SaveReasonStage.Candidate, epoch, revision,
                state.SaveRevision, before, after, actions.ToArray());
            if (proposed.ReplayMatches()) candidate = proposed;
        }
        before = after; epoch = state.OwnershipEpoch; revision = state.SaveRevision;
        actions.Clear(); deltas = 0; invalid = false;
        return candidate;
    }
}
