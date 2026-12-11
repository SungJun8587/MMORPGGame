using System;
namespace Game.ZoneCore;

public readonly record struct ExtendedCombatStats(int AccuracyBonus, int Evasion, int CriticalChance, int CriticalResistance, int CriticalBonus, int ArmorPenetration, int DamageReduction, int LevelPenaltyPerLevel)
{
    public bool IsValid => !(AccuracyBonus < 0 || AccuracyBonus > 1000 || Evasion < 0 || Evasion > 1000 || CriticalChance < 0 || CriticalChance > 1000 || CriticalResistance < 0 || CriticalResistance > 1000 || CriticalBonus < 0 || CriticalBonus > 3000 || ArmorPenetration < 0 || ArmorPenetration > 1000 || DamageReduction < 0 || DamageReduction > 1000 || LevelPenaltyPerLevel < 0 || LevelPenaltyPerLevel > 1000);
    public ExtendedCombatStats Scale(ExtendedCombatStats rate) => new((int)Math.Clamp((long)AccuracyBonus * rate.AccuracyBonus / 1000, 0, 1000), (int)Math.Clamp((long)Evasion * rate.Evasion / 1000, 0, 1000), (int)Math.Clamp((long)CriticalChance * rate.CriticalChance / 1000, 0, 1000), (int)Math.Clamp((long)CriticalResistance * rate.CriticalResistance / 1000, 0, 1000), (int)Math.Clamp((long)CriticalBonus * rate.CriticalBonus / 1000, 0, 3000), (int)Math.Clamp((long)ArmorPenetration * rate.ArmorPenetration / 1000, 0, 1000), (int)Math.Clamp((long)DamageReduction * rate.DamageReduction / 1000, 0, 1000), (int)Math.Clamp((long)LevelPenaltyPerLevel * rate.LevelPenaltyPerLevel / 1000, 0, 1000));
    public void AddTo(ref CombatStats s)
    {
        s.AccuracyBonus = (int)Math.Clamp((long)s.AccuracyBonus + AccuracyBonus, 0, 1000);
        s.Evasion = (int)Math.Clamp((long)s.Evasion + Evasion, 0, 1000);
        s.CriticalChance = (int)Math.Clamp((long)s.CriticalChance + CriticalChance, 0, 1000);
        s.CriticalResistance = (int)Math.Clamp((long)s.CriticalResistance + CriticalResistance, 0, 1000);
        s.CriticalBonus = (int)Math.Clamp((long)s.CriticalBonus + CriticalBonus, 0, 3000);
        s.ArmorPenetration = (int)Math.Clamp((long)s.ArmorPenetration + ArmorPenetration, 0, 1000);
        s.DamageReduction = (int)Math.Clamp((long)s.DamageReduction + DamageReduction, 0, 1000);
        s.LevelPenaltyPerLevel = (int)Math.Clamp((long)s.LevelPenaltyPerLevel + LevelPenaltyPerLevel, 0, 1000);
    }
}
