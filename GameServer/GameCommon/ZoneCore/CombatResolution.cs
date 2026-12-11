using System;

namespace Game.ZoneCore;

public readonly record struct CombatOutcome(int Damage, bool Miss, bool Critical);

/// <summary>서버 직접 피해 판정. 모든 확률과 보정은 천분율. 기본값 0은 기존 전투 유지.</summary>
public static class CombatResolution
{
    public static CombatOutcome Resolve(long raw, int defense, in CombatStats attacker,
        in CombatStats victim, uint attackerLevel, uint victimLevel, int minDamage, Random rng)
    {
        int hit = Math.Clamp(1000 + Math.Clamp(attacker.AccuracyBonus, 0, 1000)
            - Math.Clamp(victim.Evasion, 0, 1000), 0, 1000);
        if (hit == 0 || (hit < 1000 && rng.Next(1000) >= hit))
            return new CombatOutcome(0, true, false);
        int crit = Math.Clamp(Math.Clamp(attacker.CriticalChance, 0, 1000)
            - Math.Clamp(victim.CriticalResistance, 0, 1000), 0, 1000);
        bool critical = crit == 1000 || (crit > 0 && rng.Next(1000) < crit);
        int penetration = Math.Clamp(attacker.ArmorPenetration, 0, 1000);
        int effectiveDefense = (int)((long)Math.Max(0, defense) * (1000 - penetration) / 1000);
        long damage = SkillRules.Mitigate(raw, effectiveDefense, minDamage);
        if (critical)
            damage = damage * (1000 + (attacker.CriticalBonus == 0 ? 500 : Math.Clamp(attacker.CriticalBonus, 0, 3000))) / 1000;
        long gap = Math.Max(0L, (long)victimLevel - attackerLevel);
        long penalty = Math.Min(900L, gap * Math.Clamp(attacker.LevelPenaltyPerLevel, 0, 1000));
        damage = damage * (1000 - penalty) / 1000;
        damage = damage * (1000 - Math.Clamp(victim.DamageReduction, 0, 1000)) / 1000;
        return new CombatOutcome((int)Math.Clamp(damage, Math.Max(0, minDamage), (long)int.MaxValue), false, critical);
    }
}
