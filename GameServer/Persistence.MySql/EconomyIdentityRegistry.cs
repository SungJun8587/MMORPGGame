using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.EventLog;
using Dapper;
using MySqlConnector;

namespace Game.Persistence.MySql;

// All operations must run under the caller's player_save_version row lock, in
// the same transaction as the snapshot, ledger, identity row and outbox.
internal sealed class EconomyIdentityRegistry(int group)
{
    internal sealed class ActiveRow
    {
        public long UnitId { get; set; }
        public byte Category { get; set; }
        public byte Slot { get; set; }
        public byte Tier { get; set; }
        public bool Equipped { get; set; }
        public EquipmentHolding Holding => new((EquipmentHoldingCategory)Category, Slot, Tier);
    }

    internal sealed record Plan(bool Initialize, Dictionary<EquipmentHolding,bool> Before,
        Dictionary<EquipmentHolding,bool> After, Dictionary<EquipmentHolding,ActiveRow> Active)
    {
        public bool HasChanges => Initialize || Before.Count != After.Count ||
            Before.Any(x => !After.TryGetValue(x.Key,out bool worn) || worn != x.Value);
    }

    internal sealed record Change(long UnitId, EquipmentHolding Holding, EquipmentHoldingOperation Operation,
        bool? WasEquipped, bool? IsEquipped);

    public async Task VerifyAsync(MySqlConnection conn, MySqlTransaction? tx, CancellationToken ct)
    {
        int count = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM economy_identity_scope WHERE singleton=1 AND group_id=@Group AND feature_version=1",
            new { Group=group },tx,cancellationToken:ct)).ConfigureAwait(false);
        if (count != 1) throw new InvalidOperationException("Economy identity group/schema mismatch.");
        // At startup, check that all required tables are actually accessible.
        if (tx == null)
        {
            foreach (string sql in new[]{
                "SELECT group_id,char_id,ownership_epoch,save_revision,hash_version,payload_hash,ledger_id FROM economy_save_identity LIMIT 0",
                "SELECT group_id,char_id,initialized_ledger_id FROM economy_equipment_registry LIMIT 0",
                "SELECT unit_id,group_id,char_id,category,slot,tier,origin,created_ledger_id,retired_ledger_id,equipped,active_key FROM economy_equipment_unit LIMIT 0"
            })
                await conn.QueryAsync(new CommandDefinition(sql,transaction:tx,cancellationToken:ct)).ConfigureAwait(false);
        }
    }

    public async Task<Plan> PrepareAsync(MySqlConnection conn,MySqlTransaction tx,ulong charId,
        Dictionary<EquipmentHolding,bool> before,Dictionary<EquipmentHolding,bool> after,CancellationToken ct)
    {
        var key = new { Group=group, CharId=charId };
        long? marker = await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT initialized_ledger_id FROM economy_equipment_registry WHERE group_id=@Group AND char_id=@CharId",
            key,tx,cancellationToken:ct)).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ActiveRow>(new CommandDefinition("""
            SELECT unit_id AS UnitId,category AS Category,slot AS Slot,tier AS Tier,equipped AS Equipped
            FROM economy_equipment_unit WHERE group_id=@Group AND char_id=@CharId AND active_key=1 ORDER BY unit_id
            """,key,tx,cancellationToken:ct)).ConfigureAwait(false);
        var active = rows.ToDictionary(x=>x.Holding);
        if (!marker.HasValue)
        {
            if (active.Count != 0) throw new InvalidOperationException("Unbound equipment identity registry.");
            return new(true,before,after,active);
        }
        if (active.Count != before.Count || active.Any(x=>x.Value.UnitId<=0 || !x.Key.IsValid ||
            !before.TryGetValue(x.Key,out bool worn) || worn!=x.Value.Equipped))
            throw new InvalidOperationException("Equipment identity registry differs from committed equipment. Offline review required.");
        return new(false,before,after,active);
    }

    public async Task BindSaveAsync(MySqlConnection conn,MySqlTransaction tx,ulong charId,ulong epoch,ulong revision,
        ushort hashVersion,byte[] hash,long ledgerId,CancellationToken ct)
    {
        // A conflicting version can never replace an existing identity.
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO economy_save_identity(group_id,char_id,ownership_epoch,save_revision,hash_version,payload_hash,ledger_id)
            VALUES(@Group,@CharId,@Epoch,@Revision,@HashVersion,@Hash,@Ledger)
            """,new {Group=group,CharId=charId,Epoch=epoch,Revision=revision,HashVersion=hashVersion,Hash=hash,Ledger=ledgerId},
            tx,cancellationToken:ct)).ConfigureAwait(false);
    }

    private async Task<long> InsertUnitAsync(MySqlConnection conn,MySqlTransaction tx,ulong charId,EquipmentHolding key,
        bool worn,EquipmentHoldingOperation origin,long ledgerId,CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO economy_equipment_unit(group_id,char_id,category,slot,tier,origin,created_ledger_id,equipped)
            VALUES(@Group,@CharId,@Category,@Slot,@Tier,@Origin,@Ledger,@Worn)
            """,new {Group=group,CharId=charId,Category=(byte)key.Category,key.Slot,key.Tier,Origin=(byte)origin,Ledger=ledgerId,Worn=worn},
            tx,cancellationToken:ct)).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT LAST_INSERT_ID()",transaction:tx,cancellationToken:ct)).ConfigureAwait(false);
    }

    public async Task<List<Change>> ApplyAsync(MySqlConnection conn,MySqlTransaction tx,ulong charId,
        long ledgerId,Plan plan,CancellationToken ct)
    {
        var changes = new List<Change>();
        var active = plan.Active;
        if (plan.Initialize)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO economy_equipment_registry(group_id,char_id,initialized_ledger_id)
                VALUES(@Group,@CharId,@Ledger)
                """,new {Group=group,CharId=charId,Ledger=ledgerId},tx,cancellationToken:ct)).ConfigureAwait(false);
            // Old holdings were already committed before this audit was enabled.
            // Record an unknown historical acquisition as Baseline, never Acquired.
            foreach (var pair in plan.Before.OrderBy(x=>x.Key.Category).ThenBy(x=>x.Key.Slot).ThenBy(x=>x.Key.Tier))
            {
                long unit = await InsertUnitAsync(conn,tx,charId,pair.Key,pair.Value,EquipmentHoldingOperation.Baseline,ledgerId,ct).ConfigureAwait(false);
                active.Add(pair.Key,new ActiveRow{UnitId=unit,Category=(byte)pair.Key.Category,Slot=pair.Key.Slot,Tier=pair.Key.Tier,Equipped=pair.Value});
                changes.Add(new(unit,pair.Key,EquipmentHoldingOperation.Baseline,null,pair.Value));
            }
        }
        foreach (var pair in active.OrderBy(x=>x.Value.UnitId))
        {
            var row = pair.Value;
            if (!plan.After.TryGetValue(pair.Key,out bool worn))
            {
                int n = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE economy_equipment_unit SET retired_ledger_id=@Ledger,equipped=0
                    WHERE unit_id=@Unit AND group_id=@Group AND char_id=@CharId AND retired_ledger_id IS NULL
                    """,new {Ledger=ledgerId,Unit=row.UnitId,Group=group,CharId=charId},tx,cancellationToken:ct)).ConfigureAwait(false);
                if (n!=1) throw new InvalidOperationException("Equipment retirement conflict.");
                changes.Add(new(row.UnitId,pair.Key,EquipmentHoldingOperation.Retired,row.Equipped,null));
            }
            else if (worn != row.Equipped)
            {
                int n = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE economy_equipment_unit SET equipped=@Worn
                    WHERE unit_id=@Unit AND group_id=@Group AND char_id=@CharId AND retired_ledger_id IS NULL
                    """,new {Worn=worn,Unit=row.UnitId,Group=group,CharId=charId},tx,cancellationToken:ct)).ConfigureAwait(false);
                if (n!=1) throw new InvalidOperationException("Equipment wear conflict.");
                changes.Add(new(row.UnitId,pair.Key,EquipmentHoldingOperation.WearChanged,row.Equipped,worn));
            }
        }
        foreach (var pair in plan.After.OrderBy(x=>x.Key.Category).ThenBy(x=>x.Key.Slot).ThenBy(x=>x.Key.Tier))
        {
            if (active.ContainsKey(pair.Key)) continue;
            long unit = await InsertUnitAsync(conn,tx,charId,pair.Key,pair.Value,EquipmentHoldingOperation.Acquired,ledgerId,ct).ConfigureAwait(false);
            changes.Add(new(unit,pair.Key,EquipmentHoldingOperation.Acquired,null,pair.Value));
        }
        return changes;
    }
}
