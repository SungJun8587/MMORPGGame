namespace Game.ZoneCore;

/// <summary>Kill reward policy. Rates are per mille; no changes to quest or shop rewards.</summary>
public static class MonsterRewardPolicy
{
    public static uint GoldPermille(uint playerLevel, uint monsterLevel)
        => ((long)monsterLevel - playerLevel) switch
        {
            <= -20 => 100u,
            <= -15 => 250u,
            <= -10 => 500u,
            <= -6 => 750u,
            _ => 1000u
        };

    public static uint DropPermille(uint playerLevel, uint monsterLevel, MonsterGrade grade)
    {
        uint level = ((long)monsterLevel - playerLevel) switch
        {
            <= -20 => 250u,
            <= -15 => 500u,
            <= -10 => 750u,
            _ => 1000u
        };
        uint gradeRate = grade switch
        {
            MonsterGrade.Enhanced => 1100u,
            MonsterGrade.Elite => 1250u,
            MonsterGrade.Rare => 1500u,
            MonsterGrade.MiniBoss => 1750u,
            MonsterGrade.Boss => 2000u,
            _ => 1000u
        };
        return level * gradeRate / 1000u;
    }

    public static uint ScaleChance(uint chance, uint rate, bool cap = true)
    {
        uint scaled = (uint)((ulong)System.Math.Min(chance, 1000u) * System.Math.Min(rate, 2000u) / 1000u);
        return cap ? System.Math.Min(scaled, 1000u) : scaled;
    }
}
