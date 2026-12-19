using Game.ZoneCore;
using Game.Generated;
using Xunit;

public sealed class SkillTargetSelectionTests
{
    private sealed class ProbeZone : FieldZone<ZoneEntity>
    {
        public ProbeZone() : base(new FieldZoneConfig()) { }
        public readonly List<ulong> Hits = new();
        public uint ReportedCount;
        protected override void OnSkillCast(ZoneEntity caster, SkillTemplate skill, ulong targetId, Vec2 center, uint hitCount)
            => ReportedCount = hitCount;
        protected override void OnSkillHit(ZoneEntity caster, SkillTemplate skill, ZoneEntity victim)
            => Hits.Add(victim.Id);
    }

    private static ZoneEntity Add(ProbeZone zone, ulong id, EntityType type, float x, float y)
    {
        var entity = new ZoneEntity(id, type);
        entity.SetSpawnPos(new Vec2(x, y));
        entity.SetCombatStats(new CombatStats { MaxHp = 100 });
        Assert.Same(entity, zone.AddEntity(entity));
        return entity;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(32)]
    [InlineData(33)]
    public void AreaTargetsMatchFullSort(int limit)
    {
        using var zone = new ProbeZone();
        var caster = Add(zone, 1000, EntityType.Player, 100, 100);
        var candidates = new List<(ulong Id, float DistSq)>();
        for (int i = 39; i >= 0; --i)
        {
            float dx = 1 + i % 8;
            float dy = i % 3;
            ulong id = (ulong)i + 1;
            Add(zone, id, EntityType.Monster, 100 + dx, 100 + dy);
            candidates.Add((id, dx * dx + dy * dy));
        }
        Add(zone, 999, EntityType.Monster, 150, 150);
        var skill = new SkillTemplate { Id = 1, Shape = ESkillShape.Area, Radius = 20, Range = 20,
            MaxTargets = (uint)limit, DamagePercent = 0, FlatDamage = 0 };
        ulong ready = 0;
        Assert.Equal(SkillResult.Ok, zone.CastSkill(caster, skill, 0, new Vec2(100, 100), ref ready));
        var expected = candidates.OrderBy(x => x.DistSq).ThenBy(x => x.Id).Take(limit).Select(x => x.Id).ToArray();
        Assert.Equal(expected, zone.Hits.ToArray());
        Assert.Equal((uint)expected.Length, zone.ReportedCount);
    }
}
