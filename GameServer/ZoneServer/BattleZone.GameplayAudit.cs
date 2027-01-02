using System;
using System.Collections.Generic;
using System.Linq;
using Core.EventLog;
using Game.ZoneCommon;

namespace Game.ZoneServer;

public sealed partial class BattleZone
{
    [Flags]
    private enum AuditAssets { Currency = 1, Items = 2, Equipment = 4, All = 7 }

    // Zone-thread only. This is best-effort observational evidence, not a
    // save receipt. No protocol, recovery journal, state hash or game mutation.
    private static GameplayAuditScope? BeginGameplayAudit(ZonePlayer player,
        GameplayActionReason reason, ulong? referenceId, AuditAssets assets)
    {
        if (!ServerEventLogging.GameplayEnabled || player.OwnershipEpoch == 0) return null;
        try { return new GameplayAuditScope(player, reason, referenceId, assets); }
        catch (Exception) { player.SaveReasonTracker?.Invalidate(); ServerEventLogging.GameplayCaptureFailed(); return null; }
    }

    private sealed class GameplayAuditScope : IDisposable
    {
        private readonly ZonePlayer player;
        private readonly GameplayActionReason reason;
        private readonly ulong? referenceId;
        private readonly ulong epoch, mutation, save;
        private readonly Dictionary<uint, uint>? wallet, items;
        private readonly byte[]? owned, worn, accessories, enhance, failures;
        private readonly byte accessoryKind, accessoryTier;
        private bool finished;
        public GameplayOutcome Outcome { get; set; } = GameplayOutcome.Observed;

        public GameplayAuditScope(ZonePlayer player, GameplayActionReason reason, ulong? referenceId, AuditAssets assets)
        {
            this.player = player;
            this.reason = reason;
            this.referenceId = referenceId;
            epoch = player.OwnershipEpoch;
            mutation = player.MutationRevision;
            save = player.SaveRevision;
            if ((assets & AuditAssets.Currency) != 0) wallet = new(player.Wallet);
            if ((assets & AuditAssets.Items) != 0) items = player.Inventory.ToList().ToDictionary(x => x.Key, x => x.Value);
            if ((assets & AuditAssets.Equipment) != 0)
            {
                owned = (byte[])player.EquipOwned.Clone();
                worn = (byte[])player.Equip.Clone();
                accessories = (byte[])player.AccOwned.Clone();
                enhance = (byte[])player.EnhanceLevel.Clone();
                failures = (byte[])player.EnhanceFail.Clone();
                accessoryKind = player.AccKind;
                accessoryTier = player.AccTier;
            }
        }

        public void Dispose()
        {
            if (finished) return;
            finished = true;
            try
            {
                if (epoch != player.OwnershipEpoch) { ServerEventLogging.GameplayCaptureFailed(); return; }
                var assets = new List<GameplayAssetDelta>();
                var equipment = new List<GameplayEquipmentDelta>();
                if (wallet != null)
                    AddAmounts(assets, GameplayAssetKind.Currency, wallet, player.Wallet);
                if (items != null)
                    AddAmounts(assets, GameplayAssetKind.Item, items, player.Inventory.ToList().ToDictionary(x => x.Key, x => x.Value));
                if (owned != null)
                {
                    AddFields(equipment, GameplayEquipmentField.OwnedMask, owned, player.EquipOwned);
                    AddFields(equipment, GameplayEquipmentField.WornTier, worn!, player.Equip);
                    AddFields(equipment, GameplayEquipmentField.AccessoryOwnedMask, accessories!, player.AccOwned);
                    AddFields(equipment, GameplayEquipmentField.EnhanceLevel, enhance!, player.EnhanceLevel);
                    AddFields(equipment, GameplayEquipmentField.EnhanceFailStreak, failures!, player.EnhanceFail);
                    AddField(equipment, GameplayEquipmentField.AccessoryKind, 0, accessoryKind, player.AccKind);
                    AddField(equipment, GameplayEquipmentField.AccessoryTier, 0, accessoryTier, player.AccTier);
                }
                if (assets.Count == 0 && equipment.Count == 0) return;
                var observation = new GameplayObservation(reason, Outcome,
                    epoch, mutation, player.MutationRevision, save, player.SaveRevision, referenceId,
                    assets.ToArray(), equipment.ToArray());
                var correlation = Guid.NewGuid();
                ServerEventLogging.Gameplay(player.Id, player.ClientSessionId, observation, correlation);
                if (ServerEventLogging.SaveReasonEnabled)
                    player.SaveReasonTracker?.Record(correlation, observation);
            }
            catch (Exception) { player.SaveReasonTracker?.Invalidate(); ServerEventLogging.GameplayCaptureFailed(); }
        }

        private static void AddAmounts(List<GameplayAssetDelta> result, GameplayAssetKind kind,
            Dictionary<uint, uint> before, Dictionary<uint, uint> after)
        {
            foreach (uint id in before.Keys.Union(after.Keys).OrderBy(id => id))
            {
                uint b = before.GetValueOrDefault(id), a = after.GetValueOrDefault(id);
                if (b != a) result.Add(new(kind, id, b, a));
            }
        }

        private static void AddFields(List<GameplayEquipmentDelta> result, GameplayEquipmentField field,
            byte[] before, byte[] after)
        {
            for (int i = 0; i < before.Length; i++) AddField(result, field, i, before[i], after[i]);
        }

        private static void AddField(List<GameplayEquipmentDelta> result, GameplayEquipmentField field, int index,
            byte before, byte after)
        {
            if (before != after) result.Add(new(field, index, before, after));
        }
    }
}
