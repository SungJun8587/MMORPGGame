using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using Dapper;
using Game.ZoneCommon;
using Game.Persistence;
using MySqlConnector;

namespace Game.Persistence.MySql;

// Net changes observed at the durable save boundary, NOT individual gameplay actions.
// The game stores equipment as category/slot/tier masks, not durable item instances;
// retain real evidence; optional identity registry numbers committed holdings, not transferable items.
internal sealed class EconomySaveAudit
{
    private readonly EventSource _source;
    private readonly EconomyIdentityRegistry? _identity;
    private readonly bool _reasonEnabled;
    public EconomySaveAudit(EventSource source)
    {
        _source = source;
        if (IdentityEnabled()) _identity = new EconomyIdentityRegistry(source.GroupId);
        _reasonEnabled = ReasonEnabled();
        if (_reasonEnabled && (_identity == null || source.Role != EventServerRole.GatewayServer))
            throw new InvalidOperationException("Save reason evidence requires Gateway identity and outbox.");
    }

    private static bool ReasonEnabled()
    {
        string? flag = Environment.GetEnvironmentVariable("MMORPG_ECONOMY_REASON_ENABLED");
        if (string.IsNullOrEmpty(flag) || flag == "0") return false;
        if (flag != "1") throw new InvalidOperationException("Invalid economy reason switch.");
        return true;
    }

    private static bool IdentityEnabled()
    {
        string? flag = Environment.GetEnvironmentVariable("MMORPG_ECONOMY_IDENTITY_ENABLED");
        if (string.IsNullOrEmpty(flag) || flag == "0") return false;
        if (flag != "1") throw new InvalidOperationException("Invalid economy identity switch.");
        return true;
    }

    private sealed class AmountRow
    {
        public uint Id { get; set; }
        public uint Amount { get; set; }
    }
    private sealed record EquipEvidence(byte[] Owned, byte[] Worn, byte[] AccessoryOwned, byte AccessoryKind,
        byte AccessoryTier, byte[] Enhance, byte[] FailStreak);
    private sealed class EquipRow
    {
        public byte Category { get; set; }
        public byte Slot { get; set; }
        public byte WornTier { get; set; }
        public byte OwnedMask { get; set; }
    }
    private sealed class EnhanceRow
    {
        public byte Slot { get; set; }
        public byte Level { get; set; }
        public byte FailStreak { get; set; }
    }

    public static EventSource? OptInSource(EventServerRole role, uint zoneId = 0)
    {
        string? value = Environment.GetEnvironmentVariable("MMORPG_ECONOMY_OUTBOX_ENABLED");
        if (string.IsNullOrEmpty(value) || value == "0")
        {
            if (IdentityEnabled()) throw new InvalidOperationException("Economy identity requires outbox enabled.");
            if (ReasonEnabled()) throw new InvalidOperationException("Save reason evidence requires outbox enabled.");
            return null;
        }
        if (value != "1") throw new InvalidOperationException("Invalid economy outbox switch.");
        var scope = TopologyRuntime.Scope ?? throw new InvalidOperationException("Economy outbox requires selected group topology.");
        return EventSource.Create(role,scope.GroupId,scope.ChannelId,checked((int)zoneId),
            role == EventServerRole.GatewayServer ? scope.GatewayId : checked((int)zoneId),Guid.NewGuid());
    }

    public async Task VerifyAsync(MySqlConnection conn, MySqlTransaction? tx, CancellationToken ct)
    {
        int count = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM economy_audit_scope WHERE singleton=1 AND group_id=@Group AND feature_version=1",
            new { Group=_source.GroupId },tx,cancellationToken:ct)).ConfigureAwait(false);
        if (count != 1) throw new InvalidOperationException("Economy outbox group/schema mismatch.");
        if (_identity != null) await _identity.VerifyAsync(conn,tx,ct).ConfigureAwait(false);
    }

    private static Dictionary<uint,long> Totals(IEnumerable<KeyValuePair<uint,uint>> rows)
    {
        var result=new Dictionary<uint,long>();
        foreach(var pair in rows)
        {
            if(pair.Key==0) throw new InvalidOperationException("Invalid persisted asset ID.");
            result[pair.Key]=checked(result.GetValueOrDefault(pair.Key)+pair.Value);
        }
        return result;
    }
    private static IEnumerable<(uint Id,long Before,long After)> Differences(
        Dictionary<uint,long> before,Dictionary<uint,long> after)
    {
        foreach(uint id in before.Keys.Union(after.Keys).OrderBy(x=>x))
        {
            long b=before.GetValueOrDefault(id),a=after.GetValueOrDefault(id);
            if(b!=a) yield return (id,b,a);
        }
    }

    public async Task CaptureAsync(MySqlConnection conn,MySqlTransaction tx,PlayerState state,uint changed,
        ulong previousEpoch,ulong previousRevision,Guid? journalId,byte[]? payloadHash,CancellationToken ct)
    {
        bool wallet=(changed & PlayerStateFingerprint.WalletBit)!=0;
        bool items=(changed & PlayerStateFingerprint.ItemsBit)!=0;
        bool equip=(changed & (PlayerStateFingerprint.EquipBit | PlayerStateFingerprint.EnhanceBit))!=0;
        // Existing legacy 0/0 saves have no durable version identity.
        bool trackIdentity = _identity != null && state.OwnershipEpoch != 0;
        if (trackIdentity && (payloadHash == null || state.SaveRevision == 0 || !equip))
            throw new InvalidOperationException("Versioned identity requires exact full save payload.");
        if(!wallet && !items && !equip) return;
        bool commitEvidence = _reasonEnabled && trackIdentity && wallet && items &&
            previousEpoch == state.OwnershipEpoch && previousRevision > 0 && previousRevision < state.SaveRevision;
        Dictionary<uint,long>? oldWallet=null,newWallet=null,oldItems=null,newItems=null;
        // Caller has already acquired player_save_version and ownership/producer fences.
        var key=new {state.CharId};
        var currencyDiff=new List<(uint Id,long Before,long After)>();
        var itemDiff=new List<(uint Id,long Before,long After)>();
        if(wallet)
        {
            var old=await conn.QueryAsync<AmountRow>(new CommandDefinition(
                "SELECT currency_id AS Id, amount AS Amount FROM player_currency WHERE char_id=@CharId",key,tx,cancellationToken:ct)).ConfigureAwait(false);
            oldWallet=Totals(old.Select(x=>new KeyValuePair<uint,uint>(x.Id,x.Amount))); newWallet=Totals(state.Wallet);
            currencyDiff.AddRange(Differences(oldWallet,newWallet));
        }
        if(items)
        {
            var old=await conn.QueryAsync<AmountRow>(new CommandDefinition(
                "SELECT item_id AS Id, item_cnt AS Amount FROM player_items WHERE char_id=@CharId",key,tx,cancellationToken:ct)).ConfigureAwait(false);
            oldItems=Totals(old.Select(x=>new KeyValuePair<uint,uint>(x.Id,x.Amount))); newItems=Totals(state.Items);
            itemDiff.AddRange(Differences(oldItems,newItems));
        }
        string? equipmentBefore=null,equipmentAfter=null;
        EconomyIdentityRegistry.Plan? identityPlan=null;
        if(equip)
        {
            var rows=await conn.QueryAsync<EquipRow>(new CommandDefinition(
                "SELECT category AS Category,slot AS Slot,worn_tier AS WornTier,owned_mask AS OwnedMask FROM player_equip WHERE char_id=@CharId",key,tx,cancellationToken:ct)).ConfigureAwait(false);
            var levels=await conn.QueryAsync<EnhanceRow>(new CommandDefinition(
                "SELECT slot AS Slot,level AS Level,fail_streak AS FailStreak FROM player_enhance WHERE char_id=@CharId",key,tx,cancellationToken:ct)).ConfigureAwait(false);
            byte[] owned=new byte[PlayerState.EquipSlots],worn=new byte[PlayerState.EquipSlots],acc=new byte[PlayerState.AccessoryKinds],
                enhance=new byte[PlayerState.EnhanceSlots],fail=new byte[PlayerState.EnhanceSlots];
            byte accKind=0,accTier=0;
            foreach(var r in rows)
            {
                if(r.Category==1 && r.Slot<owned.Length){owned[r.Slot]=r.OwnedMask;worn[r.Slot]=r.WornTier;}
                else if(r.Category==2 && r.Slot<acc.Length)
                {
                    acc[r.Slot]=r.OwnedMask;
                    if(r.WornTier!=0)
                    {
                        if(trackIdentity && accTier!=0) throw new InvalidOperationException("Multiple persisted worn accessories.");
                        accKind=r.Slot;accTier=r.WornTier;
                    }
                }
                else throw new InvalidOperationException("Unknown persisted equipment slot.");
            }
            foreach(var r in levels)
            {if(r.Slot>=enhance.Length)throw new InvalidOperationException("Unknown enhancement slot.");enhance[r.Slot]=r.Level;fail[r.Slot]=r.FailStreak;}
            var beforeEvidence=new EquipEvidence(owned,worn,acc,accKind,accTier,enhance,fail);
            var afterEvidence=new EquipEvidence(
                (changed & PlayerStateFingerprint.EquipBit)!=0 ? state.EquipOwned : owned,
                (changed & PlayerStateFingerprint.EquipBit)!=0 ? state.Equip : worn,
                (changed & PlayerStateFingerprint.EquipBit)!=0 ? state.AccOwned : acc,
                (changed & PlayerStateFingerprint.EquipBit)!=0 ? (state.AccTier==0?(byte)0:state.AccKind) : accKind,
                (changed & PlayerStateFingerprint.EquipBit)!=0 ? state.AccTier : accTier,
                (changed & PlayerStateFingerprint.EnhanceBit)!=0 ? state.EnhanceLevel : enhance,
                (changed & PlayerStateFingerprint.EnhanceBit)!=0 ? state.EnhanceFail : fail);
            if (trackIdentity)
            {
                var beforeHoldings=EquipmentHolding.Decode(beforeEvidence.Owned,beforeEvidence.Worn,beforeEvidence.AccessoryOwned,beforeEvidence.AccessoryKind,beforeEvidence.AccessoryTier);
                var afterHoldings=EquipmentHolding.Decode(afterEvidence.Owned,afterEvidence.Worn,afterEvidence.AccessoryOwned,afterEvidence.AccessoryKind,afterEvidence.AccessoryTier);
                identityPlan=await _identity!.PrepareAsync(conn,tx,state.CharId,beforeHoldings,afterHoldings,ct).ConfigureAwait(false);
            }
            equipmentBefore=JsonSerializer.Serialize(beforeEvidence);
            equipmentAfter=JsonSerializer.Serialize(afterEvidence);
            if(equipmentBefore==equipmentAfter) equipmentBefore=equipmentAfter=null;
        }
        SaveAssetAmount[]? evidenceBefore=null,evidenceAfter=null;
        if (commitEvidence)
        {
            // Unrepresentable historical rows must not block a normal save just for optional evidence.
            try
            {
                evidenceBefore=SaveReasonEvidence.Snapshot(oldWallet!,oldItems!);
                evidenceAfter=SaveReasonEvidence.Snapshot(newWallet!,newItems!);
                commitEvidence=evidenceBefore.Length<=SaveReasonEvidence.MaxAmounts && evidenceAfter.Length<=SaveReasonEvidence.MaxAmounts;
            }
            catch (OverflowException) { commitEvidence=false; }
        }
        if(currencyDiff.Count==0 && itemDiff.Count==0 && equipmentBefore==null && identityPlan?.HasChanges!=true && !commitEvidence) return;
        await VerifyAsync(conn,tx,ct).ConfigureAwait(false);
        ulong? account=await conn.QuerySingleOrDefaultAsync<ulong?>(new CommandDefinition(
            "SELECT account_id FROM characters WHERE char_id=@CharId",key,tx,cancellationToken:ct)).ConfigureAwait(false);
        if(!account.HasValue || account.Value==0) throw new InvalidOperationException("Economy audit requires character/account identity.");
        long accountId=checked((long)account.Value),charId=checked((long)state.CharId);
        var transactionId=trackIdentity
            ? SaveTransactionIdentity.Create(_source.GroupId,state.CharId,state.OwnershipEpoch,state.SaveRevision,PlayerSavePayloadHash.HashVersion,payloadHash!)
            : Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO economy_save_ledger(transaction_id,group_id,channel_id,account_id,char_id,ownership_epoch,save_revision,
                journal_operation_id,occurred_utc,asset_changes,equipment_before,equipment_after)
            VALUES(@Transaction,@Group,@Channel,@Account,@CharId,@OwnershipEpoch,@SaveRevision,@Journal,@Utc,@Assets,@Before,@After)
            """,new {Transaction=transactionId.ToString("D"),Group=_source.GroupId,Channel=_source.ChannelId,Account=account.Value,
            state.CharId,state.OwnershipEpoch,state.SaveRevision,Journal=journalId?.ToString("D"),Utc=now.UtcDateTime,Assets=JsonSerializer.Serialize(new { Currency=currencyDiff.Select(d=>new {d.Id,d.Before,d.After}), Items=itemDiff.Select(d=>new {d.Id,d.Before,d.After}) }),Before=equipmentBefore,After=equipmentAfter},tx,cancellationToken:ct)).ConfigureAwait(false);
        long version=await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT LAST_INSERT_ID()",transaction:tx,cancellationToken:ct)).ConfigureAwait(false);
        if (trackIdentity)
        {
            await _identity!.BindSaveAsync(conn,tx,state.CharId,state.OwnershipEpoch,state.SaveRevision,
                PlayerSavePayloadHash.HashVersion,payloadHash!,version,ct).ConfigureAwait(false);
            if (identityPlan!.HasChanges)
            {
                var lifecycle=await _identity.ApplyAsync(conn,tx,state.CharId,version,identityPlan,ct).ConfigureAwait(false);
                foreach (var d in lifecycle)
                {
                    var holding=new EquipmentOwnershipAudit(transactionId,version,state.OwnershipEpoch,state.SaveRevision,
                        d.UnitId,d.Holding.Category,d.Holding.Slot,d.Holding.Tier,d.Operation,d.WasEquipped,d.IsEquipped);
                    var e=new ServiceEvent(Guid.NewGuid(),now,EventKind.EquipmentOwnershipRecorded,EventResult.Success,
                        accountId,charId,EquipmentOwnership:holding);
                    await InsertEnvelopeAsync(conn,tx,version,e,ct).ConfigureAwait(false);
                }
            }
        }
        if (commitEvidence)
        {
            var evidence=new SaveReasonEvidence(SaveReasonStage.Committed,state.OwnershipEpoch,previousRevision,
                state.SaveRevision,evidenceBefore!,evidenceAfter!,Array.Empty<SaveReasonAction>(),transactionId,version);
            var e=new ServiceEvent(Guid.NewGuid(),now,EventKind.SaveReasonCommitted,EventResult.Success,
                accountId,charId,SaveReason:evidence);
            await InsertEnvelopeAsync(conn,tx,version,e,ct).ConfigureAwait(false);
        }
        foreach(var d in currencyDiff)
        {
            // Unknown future game currencies are not guessed as gold/diamonds.
            if(d.Id is not (1 or 2 or 3)) continue; // Preserved in the ledger, not misclassified.
            long delta=d.After-d.Before;
            await InsertAsync(conn,tx,version,new CurrencyMovement(transactionId,version,(CurrencyType)d.Id,
                delta>0?AssetOperation.Gain:AssetOperation.Consume,AssetFlowType.Correction,CurrencyReason.SnapshotReconciliation,
                delta,d.Before,d.After),accountId,charId,now,ct).ConfigureAwait(false);
        }
        foreach(var d in itemDiff)
        {
            long delta=d.After-d.Before;
            await InsertAsync(conn,tx,version,new ItemMovement(transactionId,version,d.Id,
                delta>0?AssetOperation.Gain:AssetOperation.Consume,AssetFlowType.Correction,ItemReason.SnapshotReconciliation,
                delta,d.Before,d.After),accountId,charId,now,ct).ConfigureAwait(false);
        }
    }

    private async Task InsertAsync(MySqlConnection conn,MySqlTransaction tx,long ledgerId,EconomyChange change,
        long account,long character,DateTimeOffset now,CancellationToken ct)
    {
        var e=new ServiceEvent(Guid.NewGuid(),now,EconomyValidation.KindOf(change),EventResult.Success,account,character,Economy:change);
        await InsertEnvelopeAsync(conn,tx,ledgerId,e,ct).ConfigureAwait(false);
    }

    private async Task InsertEnvelopeAsync(MySqlConnection conn,MySqlTransaction tx,long ledgerId,ServiceEvent e,CancellationToken ct)
    {
        var envelope=new EventEnvelope(EventLogFormat.Version(e),_source,e);
        EventLogFormat.ValidateEnvelope(envelope);
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(envelope,EventLogFormat.Json);
        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO economy_event_outbox(ledger_id,event_id,payload,payload_hash) VALUES(@Ledger,@Id,@Payload,@Hash)",
            new {Ledger=ledgerId,Id=e.EventId.ToString("D"),Payload=bytes,Hash=SHA256.HashData(bytes)},tx,cancellationToken:ct)).ConfigureAwait(false);
    }
}
