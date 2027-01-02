using System.Text.Json.Serialization;
namespace Core.EventLog;
public enum EventCategory { Account = 0, Auth = 1, Session = 2, Currency = 3, Gold = 200, RedDiamond = 210, BlueDiamond = 220, Equipment = 300, EquipmentEnhance = 310, EquipmentUpgrade = 320, EquipmentOption = 330, EquipmentSocket = 340, EquipmentState = 350, Item = 400, GameplayAction = 500, EquipOwnership = 510, SaveEvidence = 520 }
public enum EventKind { RegistrationSucceeded = 0, RegistrationFailed = 1, LoginSucceeded = 2, LoginFailed = 3, Connected = 4, Disconnected = 5, CurrencyDeposit = 6, CurrencyWithdraw = 7, ZoneEntered = 8, ZoneExited = 9, CurrencyMovement = 200, EquipmentMovement = 300, EquipmentEnhancement = 310, EquipmentUpgrade = 320, EquipmentOptionChange = 330, EquipmentSocketChange = 340, EquipmentStateChange = 350, ItemMovement = 400, GameplayObserved = 500, EquipmentOwnershipRecorded = 510, SaveReasonCandidate = 520, SaveReasonCommitted = 521 }
public enum EventResult { Success = 0, InvalidCredentials = 1, DuplicateAccount = 2, Rejected = 3, Error = 4, Normal = 5, Timeout = 6, NetworkLost = 7, ServerShutdown = 8, Unknown = 9, Busy = 10, RateLimited = 11, InvalidInput = 12, InvalidToken = 13, TokenExpired = 14, Disabled = 15, AlreadyAuthenticated = 16, ProtocolError = 17, LocalClosed = 18, RemoteClosed = 19 }
public enum AuthMethod { Password = 0, Token = 1, Ticket = 2 }
public enum CurrencyReason { QuestReward = 0, MonsterDrop = 1, ShopPurchase = 2, Trade = 3, AdminAdjustment = 4, Compensation = 5, Other = 6, Unknown = 65535, MonsterReward = 100, DungeonReward = 102, BossReward = 103, EventReward = 104, AttendanceReward = 105, AchievementReward = 106, ShopSell = 201, EquipmentEnhance = 300, EquipmentUpgrade = 301, EquipmentOption = 302, EquipmentSocket = 303, EquipmentRepair = 304, EquipmentCraft = 305, AuctionPurchase = 401, AuctionSale = 402, AuctionFee = 403, Mail = 404, SkillLearn = 500, SkillUpgrade = 501, Teleport = 502, Payment = 600, Refund = 601, CurrencyExchange = 602, AdminGrant = 700, AdminRevoke = 701, Correction = 702, SnapshotReconciliation = 703 }
public sealed record EventSource(string ServerRole, int GroupId, int ChannelId, int ZoneId, int InstanceId, Guid RunId)
{
    [JsonIgnore] public EventServerRole Role => Enum.TryParse<EventServerRole>(ServerRole, out var role) && Enum.IsDefined(role) && role.ToString() == ServerRole ? role : EventServerRole.Unknown;
    public static EventSource Create(EventServerRole role, int groupId, int channelId, int zoneId, int instanceId, Guid runId)
        => role == EventServerRole.Unknown || !Enum.IsDefined(role) ? throw new ArgumentException("Invalid role") : new(role.ToString(),groupId,channelId,zoneId,instanceId,runId);
}
public sealed record CurrencyChange(Guid TransactionId, int CurrencyId, long Delta, long BalanceBefore, long BalanceAfter, long BalanceVersion, CurrencyReason Reason);
public sealed record ServiceEvent(Guid EventId, DateTimeOffset TimestampUtc, EventKind Kind, EventResult Result, long? AccountId = null, long? CharacterId = null, Guid? SessionId = null, Guid? CorrelationId = null, CurrencyChange? Currency = null, ulong? TransportSessionId = null, AuthMethod? AuthMethod = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EconomyChange? Economy = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameplayObservation? Gameplay = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EquipmentOwnershipAudit? EquipmentOwnership = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SaveReasonEvidence? SaveReason = null)
{
    [JsonIgnore] public EventCategory Category => SaveReason is not null ? EventCategory.SaveEvidence : EquipmentOwnership is not null ? EventCategory.EquipOwnership : Gameplay is not null ? EventCategory.GameplayAction : Economy is not null ? EconomyValidation.CategoryOf(Economy) : Kind switch { EventKind.RegistrationSucceeded or EventKind.RegistrationFailed => EventCategory.Account, EventKind.LoginSucceeded or EventKind.LoginFailed => EventCategory.Auth, EventKind.Connected or EventKind.Disconnected or EventKind.ZoneEntered or EventKind.ZoneExited => EventCategory.Session, EventKind.CurrencyDeposit or EventKind.CurrencyWithdraw => EventCategory.Currency, _ => throw new ArgumentException("Unknown kind") };
    public void Validate()
    {
        if (EventId == Guid.Empty || TimestampUtc == default || !Enum.IsDefined(Result) || AccountId is <= 0 || CharacterId is <= 0) throw new ArgumentException("Invalid event identity");
        if ((Kind is EventKind.RegistrationSucceeded or EventKind.LoginSucceeded or EventKind.CurrencyDeposit or EventKind.CurrencyWithdraw) && AccountId is null) throw new ArgumentException("Account required");
        if (SessionId == Guid.Empty || CorrelationId == Guid.Empty || TransportSessionId == 0 || (AuthMethod.HasValue && !Enum.IsDefined(AuthMethod.Value))) throw new ArgumentException("Invalid correlation");
        if (SaveReason is not null) { SaveReason.Validate(this); return; }
        if (EquipmentOwnership is not null) { EquipmentOwnership.Validate(this); return; }
        if (Gameplay is not null) { Gameplay.Validate(this); return; }
        if (Economy is not null) { EconomyValidation.Validate(this, Economy); return; }
        if (Category == EventCategory.Session && SessionId is null && TransportSessionId is null) throw new ArgumentException("Session required");
        if ((Kind is EventKind.ZoneEntered or EventKind.ZoneExited) && CharacterId is null) throw new ArgumentException("Character required");
        if (AuthMethod.HasValue && Category is not (EventCategory.Auth or EventCategory.Account)) throw new ArgumentException("Unexpected auth method");
        if (Category == EventCategory.Currency)
        {
            var c = Currency ?? throw new ArgumentException("Currency required");
            if (CharacterId is null || Result != EventResult.Success || c.TransactionId == Guid.Empty || c.CurrencyId <= 0 || c.BalanceVersion <= 0 || c.BalanceBefore < 0 || c.BalanceAfter < 0 || (!Enum.IsDefined(c.Reason) || (int)c.Reason > (int)CurrencyReason.Other) || c.Delta == 0 || checked(c.BalanceBefore + c.Delta) != c.BalanceAfter || (Kind == EventKind.CurrencyDeposit) != (c.Delta > 0)) throw new ArgumentException("Invalid currency change");
        }
        else if (Currency != null) throw new ArgumentException("Unexpected currency data");
        if ((Kind is EventKind.RegistrationSucceeded or EventKind.LoginSucceeded or EventKind.Connected or EventKind.ZoneEntered) && Result != EventResult.Success) throw new ArgumentException("Invalid success result");
        if ((Kind is EventKind.RegistrationFailed or EventKind.LoginFailed) && Result == EventResult.Success) throw new ArgumentException("Invalid failure result");
    }
}
public sealed record EventEnvelope(int EventVersion, EventSource Source, ServiceEvent Event);
