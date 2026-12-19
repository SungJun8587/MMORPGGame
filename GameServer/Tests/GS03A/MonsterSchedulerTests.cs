using Game.ZoneCore;
using Xunit;

public sealed class MonsterSchedulerTests
{
    private sealed class ProbeZone : FieldZone<ZoneEntity>
    {
        public ProbeZone() : base(new FieldZoneConfig()) { }
    }

    [Fact]
    public void EmptyUpdateStillRecordsTiming()
    {
        using var zone = new ProbeZone();
        var ai = new MonsterSystem(zone, null, new MonsterSystemConfig());
        ai.Update();
        Assert.Equal(1UL, ai.AiUpdateCount);
        Assert.Equal(1UL, ai.AiEmptyActiveUpdates);
        Assert.Equal(0UL, ai.AiThinkCount);
    }

    [Fact]
    public void DueIdleMonsterSleepsAndFutureMonsterIsSkipped()
    {
        using var zone = new ProbeZone();
        var ai = new MonsterSystem(zone, null, new MonsterSystemConfig { ThinkIntervalMs = 100 });
        var template = new MonsterTemplate { AggroRange = 0 };
        ulong id = MonsterIds.Base + (100UL - MonsterIds.Base % 100UL);
        var due = new Monster(id, template, ai, new Vec2(10, 10), 0);
        var future = new Monster(id + 1, template, ai, new Vec2(10, 10), 0);
        ai.Activate(due);
        ai.Activate(future);
        ai.Update();
        Assert.Equal(1UL, ai.AiThinkCount);
        Assert.Equal(1UL, ai.AiEmptyTargetCount);
        Assert.Equal(1UL, ai.AiNotDueCount);
        Assert.Equal(1, ai.ActiveCount);
        ai.Update();
        Assert.Equal(1UL, ai.AiThinkCount);
        Assert.Equal(2UL, ai.AiNotDueCount);
    }
}
