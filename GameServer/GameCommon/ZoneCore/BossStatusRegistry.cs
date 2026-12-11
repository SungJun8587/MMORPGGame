using System;
using System.Collections.Generic;

namespace Game.ZoneCore;

// Runtime entity IDs are valid only for the current zone instance.
public readonly record struct BossStatus(
    ulong EntityId, uint MonsterId, uint Level, MonsterGrade Grade,
    float X, float Y, bool Alive, ulong? RemainingMs);

internal sealed class BossStatusRegistry
{
    private sealed class Entry
    {
        internal BossStatus Status;
        internal ulong? Due;
    }

    internal ulong Revision { get; private set; }

    private readonly Dictionary<ulong, Entry> _entries = new();

    internal void Register(Monster monster)
    {
        if (monster.IsSummoned ||
            (monster.Grade != MonsterGrade.Rare &&
             monster.Grade != MonsterGrade.MiniBoss &&
             monster.Grade != MonsterGrade.Boss))
            return;

        if (_entries.TryAdd(monster.Id, new Entry
        {
            Status = new BossStatus(monster.Id, monster.Template.Id,
                monster.Level, monster.Grade, monster.Anchor.X,
                monster.Anchor.Y, true, null)
        })) Revision++;
    }

    internal void Died(ulong id, ulong now, uint delay)
    {
        if (!_entries.TryGetValue(id, out var entry) || !entry.Status.Alive)
            return;
        Revision++;
        entry.Status = entry.Status with { Alive = false };
        entry.Due = delay == FieldZoneBase.NoRespawn ? null :
            now > ulong.MaxValue - delay ? ulong.MaxValue : now + delay;
    }

    internal void Respawned(ulong id)
    {
        if (!_entries.TryGetValue(id, out var entry))
            return;
        if (entry.Status.Alive) return;
        Revision++;
        entry.Status = entry.Status with { Alive = true };
        entry.Due = null;
    }

    internal void Remove(ulong id) { if (_entries.Remove(id)) Revision++; }

    internal BossStatus[] Snapshot(ulong now)
    {
        var result = new BossStatus[_entries.Count];
        int i = 0;
        foreach (var entry in _entries.Values)
        {
            ulong? remaining = entry.Due is ulong due
                ? (due > now ? due - now : 0UL) : null;
            result[i++] = entry.Status with { RemainingMs = remaining };
        }
        Array.Sort(result, (a, b) => a.EntityId.CompareTo(b.EntityId));
        return result;
    }
}
