namespace Game.ZoneServer;

/// <summary>몬스터 처치 경험치에만 적용하는 레벨 차이 보정.</summary>
internal static class MonsterExperiencePolicy
{
    internal static uint Permille(uint playerLevel, uint monsterLevel)
    {
        long delta = (long)monsterLevel - playerLevel;
        return delta switch
        {
            <= -20 => 0u,
            <= -15 => 100u,
            <= -10 => 250u,
            <= -6 => 500u,
            <= -3 => 750u,
            <= 2 => 1000u,
            <= 5 => 1100u,
            <= 9 => 1000u,
            _ => 750u
        };
    }

    internal static uint Apply(uint baseExp, uint playerLevel, uint monsterLevel)
    {
        ulong value = (ulong)baseExp * Permille(playerLevel, monsterLevel) / 1000UL;
        return value > uint.MaxValue ? uint.MaxValue : (uint)value;
    }
}
