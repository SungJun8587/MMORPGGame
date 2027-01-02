using System.Text.Json.Serialization;

namespace Core.EventLog;

public enum SaveReasonStage : byte { Candidate = 1, Committed = 2 }
public sealed record SaveAssetAmount(
    [property: JsonRequired] GameplayAssetKind Kind, [property: JsonRequired] uint Id,
    [property: JsonRequired] uint Amount);
public sealed record SaveReasonAction(
    [property: JsonRequired] Guid CorrelationId, [property: JsonRequired] GameplayActionReason Reason,
    [property: JsonRequired] GameplayOutcome Outcome, ulong? ReferenceId,
    [property: JsonRequired] GameplayAssetDelta[] Assets);

// Evidence of an observed asset chain matched to a committed SAVE, not an atomic gameplay transaction.
public sealed record SaveReasonEvidence(
    [property: JsonRequired] SaveReasonStage Stage,
    [property: JsonRequired] ulong OwnershipEpoch, [property: JsonRequired] ulong BaseRevision,
    [property: JsonRequired] ulong SaveRevision, [property: JsonRequired] SaveAssetAmount[] Before,
    [property: JsonRequired] SaveAssetAmount[] After, [property: JsonRequired] SaveReasonAction[] Actions,
    Guid? TransactionId = null, long? LedgerId = null)
{
    public const int MaxActions = 64, MaxDeltas = 256, MaxAmounts = 256;
    public static SaveAssetAmount[] Snapshot(IEnumerable<KeyValuePair<uint,uint>> wallet,
        IEnumerable<KeyValuePair<uint,uint>> items) =>
        Snapshot(wallet.Select(x => new KeyValuePair<uint,long>(x.Key,x.Value)),
                 items.Select(x => new KeyValuePair<uint,long>(x.Key,x.Value)));
    public static SaveAssetAmount[] Snapshot(IEnumerable<KeyValuePair<uint,long>> wallet,
        IEnumerable<KeyValuePair<uint,long>> items) =>
        wallet.Select(x => new SaveAssetAmount(GameplayAssetKind.Currency,x.Key,checked((uint)x.Value)))
        .Concat(items.Select(x => new SaveAssetAmount(GameplayAssetKind.Item,x.Key,checked((uint)x.Value))))
        .Where(x => x.Amount != 0).OrderBy(x => x.Kind).ThenBy(x => x.Id).ToArray();

    private static bool Canonical(SaveAssetAmount[] values)
    {
        if (values == null || values.Length > MaxAmounts) return false;
        SaveAssetAmount? prev = null;
        foreach (var a in values)
        {
            if (a == null || !Enum.IsDefined(a.Kind) || a.Id == 0 || a.Amount == 0 ||
                (prev != null && ((int)a.Kind < (int)prev.Kind || (a.Kind == prev.Kind && a.Id <= prev.Id)))) return false;
            prev = a;
        }
        return true;
    }
    public bool ReplayMatches()
    {
        if (!Canonical(Before) || !Canonical(After) || Actions == null || Actions.Length is < 1 or > MaxActions)
            return false;
        var current = Before.ToDictionary(x => (x.Kind,x.Id), x => x.Amount);
        var ids = new HashSet<Guid>();
        int count = 0;
        foreach (var action in Actions)
        {
            if (action == null || action.CorrelationId == Guid.Empty || !ids.Add(action.CorrelationId) ||
                action.Reason == GameplayActionReason.Unknown || !Enum.IsDefined(action.Reason) ||
                !Enum.IsDefined(action.Outcome) ||
                (action.Outcome != GameplayOutcome.Observed && action.Reason != GameplayActionReason.EquipmentEnhance) ||
                action.Assets == null || action.Assets.Length == 0 || action.Assets.Length > MaxDeltas - count) return false;
            count += action.Assets.Length;
            var keys = new HashSet<(GameplayAssetKind,uint)>();
            foreach (var d in action.Assets)
            {
                if (d == null || !Enum.IsDefined(d.Kind) || d.Id == 0 || d.Before == d.After ||
                    !keys.Add((d.Kind,d.Id)) || current.GetValueOrDefault((d.Kind,d.Id)) != d.Before) return false;
                if (d.After == 0) current.Remove((d.Kind,d.Id)); else current[(d.Kind,d.Id)] = d.After;
            }
        }
        return current.Count == After.Length && After.All(x => current.GetValueOrDefault((x.Kind,x.Id)) == x.Amount);
    }
    public void Validate(ServiceEvent e)
    {
        if (e.CharacterId is null || e.Currency != null || e.Economy != null || e.Gameplay != null ||
            e.EquipmentOwnership != null || e.AuthMethod != null || OwnershipEpoch == 0 ||
            BaseRevision == 0 || BaseRevision >= SaveRevision || !Canonical(Before) || !Canonical(After))
            throw new ArgumentException("Invalid save evidence.");
        if (Stage == SaveReasonStage.Candidate)
        {
            if (e.Kind != EventKind.SaveReasonCandidate || e.Result != EventResult.Normal ||
                TransactionId != null || LedgerId != null || !ReplayMatches())
                throw new ArgumentException("Invalid save candidate.");
        }
        else if (Stage != SaveReasonStage.Committed || e.Kind != EventKind.SaveReasonCommitted ||
                 e.Result != EventResult.Success || e.AccountId == null || TransactionId == null ||
                 TransactionId == Guid.Empty || LedgerId is null or <= 0 || Actions == null || Actions.Length != 0)
            throw new ArgumentException("Invalid committed evidence.");
    }
}
