using Game.ZoneCore;

namespace Game.ZoneServer;

/// <summary>Special-grade bonus rolls; existing item definitions only.</summary>
internal static class BossRewardPolicy
{
    internal static uint Tier(MonsterGrade grade) => grade switch
    {
        MonsterGrade.Rare => 1u,
        MonsterGrade.MiniBoss => 2u,
        MonsterGrade.Boss => 3u,
        _ => 0u
    };

    internal static uint Chance(MonsterGrade grade, bool accessory) => grade switch
    {
        MonsterGrade.Rare => accessory ? 50u : 100u,
        MonsterGrade.MiniBoss => accessory ? 100u : 200u,
        MonsterGrade.Boss => accessory ? 200u : 350u,
        _ => 0u
    };

    internal static uint LevelRate(uint playerLevel, uint monsterLevel)
        => ((long)monsterLevel - playerLevel) switch
        {
            <= -20 => 250u,
            <= -15 => 500u,
            <= -10 => 750u,
            _ => 1000u
        };
}
