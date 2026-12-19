using Game.ZoneCore;
using Game.Generated;
using Xunit;

public sealed class EntityUpdateTests
{
    private sealed class ProbeZone : FieldZone<ZoneEntity>
    {
        public ProbeZone() : base(new FieldZoneConfig()) { }
        public void Step() => base.OnUpdate(50);
        public ulong RemoveOnExpiry;
        public int Expired;
        protected override void OnStatusEnded(ZoneEntity entity, uint statusId, StatusEndReason reason)
        {
            ++Expired;
            if (RemoveOnExpiry != 0)
            {
                ulong id = RemoveOnExpiry;
                RemoveOnExpiry = 0;
                RemoveEntity(id);
            }
        }
    }
    private static ZoneEntity Add(ProbeZone zone, ulong id)
    {
        var e = new ZoneEntity(id, EntityType.Monster);
        e.SetSpawnPos(new Vec2(10, 10));
        e.SetCombatStats(new CombatStats { MaxHp = 100 });
        Assert.Same(e, zone.AddEntity(e));
        return e;
    }
    [Fact]
    public void ExpiryCallbackCanRemoveAnotherStatusHolder()
    {
        using var zone = new ProbeZone();
        var a = Add(zone, 1);
        var b = Add(zone, 2);
        var status = new StatusTemplate { Id = 1, Kind = EStatusKind.Dot, DurationMs = 0, TickMs = 0 };
        Assert.True(zone.ApplyStatus(a, status, null));
        Assert.True(zone.ApplyStatus(b, status, null));
        zone.RemoveOnExpiry = b.Id;
        zone.Step();
        Assert.Equal(1, zone.Expired);
        Assert.Null(zone.FindEntity(b.Id));
        zone.Step();
        Assert.Equal(1, zone.Expired);
    }
    [Fact]
    public void EmptyUpdateAndRepeatedExpiryDoNotRetainWork()
    {
        using var zone = new ProbeZone();
        zone.Step();
        var a = Add(zone, 1);
        var status = new StatusTemplate { Id = 1, Kind = EStatusKind.Dot, DurationMs = 0, TickMs = 0 };
        for (int i = 0; i < 10; ++i)
        {
            Assert.True(zone.ApplyStatus(a, status, null));
            zone.Step();
            zone.Step();
        }
        Assert.Equal(10, zone.Expired);
    }
}
