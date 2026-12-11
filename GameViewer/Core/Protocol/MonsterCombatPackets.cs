namespace GameViewer.Core.Protocol
{
    public static class MonsterCombatPackets
    {
        public const ushort Profile = 2200, HeroStats = 2201, Outcome = 2202;
        public static bool Valid(Frame f, int size)
        {
            if (f.Data == null || f.Data.Length != size) return false;
            var r = new PacketReader(f.Data, 0);
            return r.U16() == size && r.U16() == f.Type;
        }
    }
    public sealed class ExtendedHeroStats
    {
        public int AccuracyBonus, Evasion, CriticalChance, CriticalResistance, CriticalBonus, ArmorPenetration, DamageReduction, LevelPenaltyPerLevel;
        public static ExtendedHeroStats Read(PacketReader r)
        {
            return new ExtendedHeroStats { AccuracyBonus = r.I32(), Evasion = r.I32(), CriticalChance = r.I32(), CriticalResistance = r.I32(), CriticalBonus = r.I32(), ArmorPenetration = r.I32(), DamageReduction = r.I32(), LevelPenaltyPerLevel = r.I32() };
        }
    }
}
