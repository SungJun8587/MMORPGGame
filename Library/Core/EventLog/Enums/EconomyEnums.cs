namespace Core.EventLog;

// Stable persisted numeric codes; never renumber/reuse.
public enum CurrencyType : byte { Unknown = 0, Gold = 1, BlueDiamond = 2, RedDiamond = 3 }
public enum AssetOperation : byte { Unknown = 0, Gain = 1, Consume = 2 }
public enum AssetFlowType : byte { Unknown = 0, Create = 1, Destroy = 2, TransferIn = 3, TransferOut = 4, Correction = 5 }
public enum EquipmentReason : ushort
{
    Unknown = 0, MonsterDrop = 100, BossDrop = 101, QuestReward = 102, DungeonReward = 103, EventReward = 104, Craft = 105,
    ShopPurchase = 200, ShopSell = 201, Trade = 300, Auction = 301, Mail = 302,
    Dismantle = 400, Destroy = 401, EnhanceDestroy = 402, Expired = 403, CraftMaterial = 404,
    AdminGrant = 500, AdminRevoke = 501, Restore = 502
}
public enum ItemReason : ushort
{
    Unknown = 0, MonsterDrop = 100, BossDrop = 101, QuestReward = 102, DungeonReward = 103, EventReward = 104,
    Gathering = 105, Craft = 106, EquipmentDismantle = 107, ShopPurchase = 200, ShopSell = 201,
    Use = 300, CraftMaterial = 301, EnhanceMaterial = 302, UpgradeMaterial = 303, OptionMaterial = 304,
    SocketMaterial = 305, QuestSubmit = 306, Trade = 400, Auction = 401, Mail = 402,
    Destroy = 500, Expired = 501, AdminGrant = 600, AdminRevoke = 601, Restore = 602, Refund = 603, SnapshotReconciliation = 604
}
// Audit outcome, NOT the wire protocol's Game.ZoneCommon.EnhanceResult.
public enum EquipmentEnhanceOutcome : byte { Unknown = 0, Success = 1, Failure = 2 }
public enum EnhanceFailureAction : byte { None = 0, Keep = 1, Downgrade = 2, Destroy = 3 }
public enum EquipmentUpgradeOperation : byte { Unknown = 0, Upgrade = 1, Downgrade = 2, Evolution = 3, Promotion = 4 }
public enum EquipmentOptionOperation : byte { Unknown = 0, Generate = 1, Reroll = 2, Add = 3, Remove = 4, Upgrade = 5, Lock = 6, Unlock = 7, Enchant = 8 }
public enum EquipmentSocketOperation : byte { Unknown = 0, Create = 1, Expand = 2, Insert = 3, Remove = 4, Replace = 5 }
public enum EquipmentStateOperation : byte { Unknown = 0, Equip = 1, Unequip = 2, Bind = 10, Unbind = 11, Lock = 20, Unlock = 21, Repair = 30, DurabilityChange = 31, ExtendExpiration = 40 }
public enum EventServerRole : byte { Unknown = 0, AccountServer = 1, GatewayServer = 2, ZoneServer = 3, PatchServer = 4, LogServer = 5 }
