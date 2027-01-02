namespace Core.EventLog;

public static class EconomyValidation
{
    public static EventCategory CategoryOf(EconomyChange change) => change switch
    {
        CurrencyMovement { CurrencyType: CurrencyType.Gold } => EventCategory.Gold,
        CurrencyMovement { CurrencyType: CurrencyType.RedDiamond } => EventCategory.RedDiamond,
        CurrencyMovement { CurrencyType: CurrencyType.BlueDiamond } => EventCategory.BlueDiamond,
        EquipmentMovement => EventCategory.Equipment,
        EquipmentEnhancement => EventCategory.EquipmentEnhance,
        EquipmentUpgrade => EventCategory.EquipmentUpgrade,
        EquipmentOptionChange => EventCategory.EquipmentOption,
        EquipmentSocketChange => EventCategory.EquipmentSocket,
        EquipmentStateChange => EventCategory.EquipmentState,
        ItemMovement => EventCategory.Item,
        _ => throw new ArgumentException("Unknown economic category.")
    };

    public static EventKind KindOf(EconomyChange change) => change switch
    {
        CurrencyMovement => EventKind.CurrencyMovement,
        EquipmentMovement => EventKind.EquipmentMovement,
        ItemMovement => EventKind.ItemMovement,
        EquipmentEnhancement => EventKind.EquipmentEnhancement,
        EquipmentUpgrade => EventKind.EquipmentUpgrade,
        EquipmentOptionChange => EventKind.EquipmentOptionChange,
        EquipmentSocketChange => EventKind.EquipmentSocketChange,
        EquipmentStateChange => EventKind.EquipmentStateChange,
        _ => throw new ArgumentException("Unknown economic kind.")
    };

    public static void Validate(ServiceEvent e, EconomyChange change)
    {
        change.ValidateCommon();
        if (e.Kind != KindOf(change) || e.AccountId is null ||
            (e.CharacterId is null && change is not CurrencyMovement { CurrencyType: CurrencyType.BlueDiamond }) ||
            e.Currency != null || e.AuthMethod.HasValue)
            throw new ArgumentException("Economic event identity mismatch.");
        _ = CategoryOf(change);
        if (change is not EquipmentEnhancement && e.Result != EventResult.Success)
            throw new ArgumentException("Only committed movements or successful state changes can be recorded.");
        switch (change)
        {
            case CurrencyMovement c:
                EconomyChange.Defined(c.CurrencyType);
                EconomyChange.Defined(c.Reason, allowZero: true);
                if (c.Reason == CurrencyReason.Unknown) throw new ArgumentException("Unknown currency reason.");
                EconomyChange.Movement(c.Operation,c.Flow,c.Delta,c.BalanceBefore,c.BalanceAfter);
                break;
            case ItemMovement i:
                if (i.ItemId == 0 || i.ItemInstanceId is <= 0) throw new ArgumentException("Invalid item ID.");
                EconomyChange.Defined(i.Reason);
                EconomyChange.Movement(i.Operation,i.Flow,i.Delta,i.QuantityBefore,i.QuantityAfter);
                Counterparty(i.CounterpartyCharacterId,e.CharacterId,i.Flow);
                break;
            case EquipmentMovement m:
                EconomyChange.EquipmentId(m.EquipmentInstanceId,m.ItemId);
                EconomyChange.Defined(m.Reason);
                long delta = m.Operation == AssetOperation.Gain ? 1 : -1;
                EconomyChange.Movement(m.Operation,m.Flow,delta,delta > 0 ? 0 : 1,delta > 0 ? 1 : 0);
                Counterparty(m.CounterpartyCharacterId,e.CharacterId,m.Flow);
                Snapshot(m.Snapshot);
                break;
            case EquipmentEnhancement h:
                EconomyChange.EquipmentId(h.EquipmentInstanceId,h.ItemId);
                EconomyChange.Defined(h.Outcome); EconomyChange.Defined(h.FailureAction,true);
                if (h.EnhanceBefore < 0 || h.EnhanceAfter < 0 ||
                    (h.Outcome == EquipmentEnhanceOutcome.Success
                     ? e.Result != EventResult.Success || h.FailureAction != EnhanceFailureAction.None || h.EnhanceAfter <= h.EnhanceBefore
                     : e.Result != EventResult.Rejected || h.FailureAction == EnhanceFailureAction.None ||
                       (h.FailureAction == EnhanceFailureAction.Keep && h.EnhanceAfter != h.EnhanceBefore) ||
                       (h.FailureAction == EnhanceFailureAction.Downgrade && h.EnhanceAfter >= h.EnhanceBefore) ||
                       (h.FailureAction == EnhanceFailureAction.Destroy && h.EnhanceAfter != 0)))
                    throw new ArgumentException("Invalid enhancement outcome.");
                break;
            case EquipmentUpgrade u:
                EconomyChange.EquipmentId(u.EquipmentInstanceId,u.ItemId);
                EconomyChange.Defined(u.Operation);
                if (u.ItemIdAfter == 0 || u.GradeBefore <= 0 || u.GradeAfter <= 0 ||
                    (u.GradeBefore == u.GradeAfter && u.ItemId == u.ItemIdAfter) ||
                    ((u.Operation is EquipmentUpgradeOperation.Upgrade or EquipmentUpgradeOperation.Promotion) && u.GradeAfter <= u.GradeBefore) ||
                    (u.Operation == EquipmentUpgradeOperation.Downgrade && u.GradeAfter >= u.GradeBefore))
                    throw new ArgumentException("Invalid upgrade.");
                break;
            case EquipmentOptionChange o:
                EconomyChange.EquipmentId(o.EquipmentInstanceId,o.ItemId); EconomyChange.Defined(o.Operation);
                Options(o.Before); Options(o.After);
                if (o.Before.SequenceEqual(o.After) ||
                    (o.Operation == EquipmentOptionOperation.Generate && (o.Before.Length != 0 || o.After.Length == 0)) ||
                    (o.Operation == EquipmentOptionOperation.Add && o.After.Length <= o.Before.Length) ||
                    (o.Operation == EquipmentOptionOperation.Remove && o.After.Length >= o.Before.Length) ||
                    ((o.Operation is EquipmentOptionOperation.Lock or EquipmentOptionOperation.Unlock) &&
                     (o.Before.Length != o.After.Length ||
                      !o.Before.Zip(o.After).All(pair => pair.First.OptionId == pair.Second.OptionId && pair.First.Value == pair.Second.Value) ||
                      !o.Before.Zip(o.After).Any(pair => pair.First.Locked != pair.Second.Locked) ||
                      o.Before.Zip(o.After).Any(pair => pair.First.Locked != pair.Second.Locked && pair.Second.Locked != (o.Operation == EquipmentOptionOperation.Lock)))))
                    throw new ArgumentException("Invalid option operation.");
                break;
            case EquipmentSocketChange s:
                EconomyChange.EquipmentId(s.EquipmentInstanceId,s.ItemId); EconomyChange.Defined(s.Operation);
                Sockets(s.Before); Sockets(s.After);
                ValidateSocketOperation(s);
                break;
            case EquipmentStateChange state:
                EconomyChange.EquipmentId(state.EquipmentInstanceId,state.ItemId); EconomyChange.Defined(state.Operation);
                State(state);
                break;
            default: throw new ArgumentException("Unsupported economic event.");
        }
    }

    private static void Counterparty(long? other,long? self,AssetFlowType flow)
    {
        if (other is <= 0 || (other.HasValue && (other == self || flow is not (AssetFlowType.TransferIn or AssetFlowType.TransferOut))))
            throw new ArgumentException("Invalid counterparty.");
    }
    private static void Snapshot(EquipmentSnapshot s)
    {
        if (s is null || s.EnhanceLevel < 0 || s.GradeId <= 0 || s.Durability < 0)
            throw new ArgumentException("Invalid equipment snapshot.");
        Utc(s.ExpiresUtc); Options(s.Options); Sockets(s.Sockets);
    }
    private static void Options(EquipmentOptionValue[] values)
    {
        if (values is null || values.Length > 128 || values.Any(x => x is null || x.OptionId == 0))
            throw new ArgumentException("Invalid option snapshot.");
    }
    private static void Sockets(EquipmentSocketValue[] values)
    {
        if (values is null || values.Length > 64 || values.Any(x => x is null || x.Slot < 0 || x.Slot >= 64) ||
            values.Select(x => x.Slot).Distinct().Count() != values.Length)
            throw new ArgumentException("Invalid socket snapshot.");
    }
    private static void ValidateSocketOperation(EquipmentSocketChange s)
    {
        var before = s.Before.ToDictionary(x => x.Slot,x => x.GemItemId);
        var after = s.After.ToDictionary(x => x.Slot,x => x.GemItemId);
        if (s.Operation is EquipmentSocketOperation.Create or EquipmentSocketOperation.Expand)
        {
            if ((s.Operation == EquipmentSocketOperation.Create && before.Count != 0) ||
                after.Count <= before.Count || before.Any(x => !after.TryGetValue(x.Key,out var value) || value != x.Value) ||
                after.Any(x => !before.ContainsKey(x.Key) && x.Value != 0))
                throw new ArgumentException("Invalid socket expansion.");
            return;
        }
        if (!before.Keys.ToHashSet().SetEquals(after.Keys))
            throw new ArgumentException("Socket operation changed slots.");
        var changed = before.Where(x => after[x.Key] != x.Value).ToArray();
        if (changed.Length != 1) throw new ArgumentException("Expected one changed socket.");
        var c=changed[0];
        uint target=after[c.Key];
        if (s.Operation switch
        {
            EquipmentSocketOperation.Insert => c.Value != 0 || target == 0,
            EquipmentSocketOperation.Remove => c.Value == 0 || target != 0,
            EquipmentSocketOperation.Replace => c.Value == 0 || target == 0,
            _ => true
        }) throw new ArgumentException("Invalid socket movement.");
    }
    private static void Utc(DateTimeOffset? time)
    {
        if (time.HasValue && (time.Value.Offset != TimeSpan.Zero || time.Value.Year < 1000))
            throw new ArgumentException("Expected UTC timestamp.");
    }
    private static void State(EquipmentStateChange s)
    {
        Utc(s.BeforeExpiresUtc); Utc(s.AfterExpiresUtc);
        if (s.Operation is EquipmentStateOperation.Repair or EquipmentStateOperation.DurabilityChange)
        {
            if (s.BeforeFlag.HasValue || s.AfterFlag.HasValue || s.BeforeExpiresUtc.HasValue || s.AfterExpiresUtc.HasValue ||
                s.BeforeDurability is null or < 0 || s.AfterDurability is null or < 0 ||
                s.BeforeDurability == s.AfterDurability ||
                (s.Operation == EquipmentStateOperation.Repair && s.AfterDurability <= s.BeforeDurability))
                throw new ArgumentException("Invalid durability change.");
        }
        else if (s.Operation == EquipmentStateOperation.ExtendExpiration)
        {
            if (s.BeforeFlag.HasValue || s.AfterFlag.HasValue || s.BeforeDurability.HasValue || s.AfterDurability.HasValue ||
                !s.BeforeExpiresUtc.HasValue || !s.AfterExpiresUtc.HasValue || s.AfterExpiresUtc <= s.BeforeExpiresUtc)
                throw new ArgumentException("Invalid expiration change.");
        }
        else
        {
            bool target = s.Operation is EquipmentStateOperation.Equip or EquipmentStateOperation.Bind or EquipmentStateOperation.Lock;
            if (s.BeforeDurability.HasValue || s.AfterDurability.HasValue || s.BeforeExpiresUtc.HasValue || s.AfterExpiresUtc.HasValue ||
                s.BeforeFlag != !target || s.AfterFlag != target)
                throw new ArgumentException("Invalid equipment flag change.");
        }
    }
}
