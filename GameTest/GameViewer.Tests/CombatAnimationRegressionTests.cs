using System;
using System.IO;
using Core.Gfx;
using GameViewer.Core.Model3D;
using GameViewer.Core.Protocol;
using GameViewer.Core.World;
using Pk = GameViewer.Core.Protocol.ServerPackets;

namespace GameViewer.Tests
{
    public static class CombatAnimationRegressionTests
    {
        private static void Apply(WorldModel w, byte[] bytes, long now) => w.Apply(Pk.F(bytes), now);

        public static void Movement()
        {
            WorldModel w = WorldTests.NewWorld();
            ulong player = w.Self.Id, monster = 200;
            Apply(w, Pk.Spawn(monster, EntityType.Monster, 20, 20, 20, 20, 2, false, 100, 100, false, 1), 0);
            foreach (ulong id in new[] { player, monster })
            {
                Entity e = w.Find(id);
                Apply(w, Pk.Move(id, 10, 10, 16, 10, 6), 1000);
                T.Check(e.AnimationMovingAt(1000, out double start), "active at exact packet time");
                T.Near(0, start, 1e-5, "first segment starts at zero");
                T.Near(1.2, e.AnimationTravelAt(1200), 1e-5, "movement distance");
                Apply(w, Pk.Move(id, 11.2f, 10, 11.2f, 16, 6), 1200);
                T.Near(1.2, e.AnimationTravelAt(1200), 1e-5, "direction change retains phase");
                e.PosAt(1300, out float x, out float y);
                T.Near(11.2, x, 1e-4, "authoritative X unchanged");
                T.Near(10.6, y, 1e-4, "authoritative speed unchanged");
                T.Near(1.8, e.AnimationTravelAt(1300), 1e-5, "accumulated next segment");
                T.Check(!e.WalkingAt(2201, out _), "physics arrives normally");
                T.Check(e.AnimationMovingAt(2240, out double frozen), "short visual-only gap");
                T.Near(7.2, frozen, 1e-5, "grace does not advance distance");
                T.Check(!e.AnimationMovingAt(2400, out _), "grace expires");
                Apply(w, Pk.Stop(id, 11.2f, 16, true), 2400);
                T.Check(!e.AnimationMovingAt(2401, out _), "explicit stop is immediate");
                Apply(w, Pk.Move(id, 11.2f, 16, 16, 16, 6), 2500);
                T.Near(7.2, e.AnimationTravelAt(2500), 1e-5, "new segment after stop retains distance");
            }
            Apply(w, Pk.Correct(CorrectPosReason.Teleported, 80, 80), 2600);
            T.Near(0, w.Self.AnimationTravelAt(2600), 1e-5, "teleport resets visual phase");
            T.Check(!w.Self.AnimationMovingAt(2600, out _), "teleport not locomotion");
        }

        public static void Events()
        {
            WorldModel w = WorldTests.NewWorld();
            ulong player = w.Self.Id, monster = 200, other = 201;
            Apply(w, Pk.Spawn(monster, EntityType.Monster, 11, 10, 11, 10, 2, false, 100, 100, false, 1), 0);
            Apply(w, Pk.Spawn(other, EntityType.Monster, 12, 10, 12, 10, 2, false, 100, 100, false, 1), 0);
            Entity m = w.Find(monster);
            uint basic = WorldModel.BasicAttackSkillIdBase + 1;
            Apply(w, Pk.Cast(monster, basic, player, 10, 10, 200), 1000);
            T.Check(m.Casting, "basic windup");
            Apply(w, Pk.Skill(monster, basic, player, 10, 10, 1), 1200);
            uint seq = m.AttackVisualSequence;
            Apply(w, Pk.Damage(monster, player, 10, 100, 150), 1230);
            T.Eq(1200L, m.AttackAnimMs, "release then damage not restarted");
            T.Eq(seq, m.AttackVisualSequence, "one visual attack");
            T.Eq(100, w.Self.Hp, "damage still applied");
            Apply(w, Pk.Damage(monster, player, 10, 90, 150), 1300);
            T.Eq(1300L, m.AttackAnimMs, "next hit not suppressed");
            Apply(w, Pk.Skill(monster, basic, player, 10, 10, 1), 1330);
            T.Eq(1300L, m.AttackAnimMs, "damage then matching release not restarted");
            Apply(w, Pk.Skill(player, 4, monster, 11, 10, 1), 2000);
            Apply(w, Pk.Damage(player, other, 1, 99, 100), 2020);
            T.Eq(2020L, w.Self.AttackAnimMs, "different target not suppressed");
            Apply(w, Pk.Damage(player, monster, 1, 99, 100), 2040);
            T.Eq(2020L, w.Self.AttackAnimMs, "matching skill damage consumes allowance");
            Apply(w, Pk.Damage(player, monster, 1, 98, 100), 2060);
            T.Eq(2060L, w.Self.AttackAnimMs, "next same-target damage not suppressed");
            Apply(w, Pk.Damage(player, monster, 1, 97, 100), 2200);
            Apply(w, Pk.Skill(player, 4, monster, 11, 10, 1), 2230);
            T.Eq(2200L, w.Self.AttackAnimMs, "direct skill reverse packet order");
            Apply(w, Pk.Damage(player, monster, 1, 96, 100), 2250);
            T.Eq(2250L, w.Self.AttackAnimMs, "reverse order consumes one hit");
            Apply(w, Pk.Projectile(99, player, 3, monster, 10, 10, 11, 10, 900), 3000);
            Apply(w, Pk.Damage(player, monster, 1, 97, 100), 3900);
            T.Eq(3000L, w.Self.AttackAnimMs, "delayed projectile damage");
            Apply(w, Pk.Impact(99, player, 3, 11, 10, 1), 3910);
            Apply(w, Pk.Damage(player, monster, 1, 96, 100), 3920);
            T.Eq(3920L, w.Self.AttackAnimMs, "impact does not replenish consumed allowance");
            Apply(w, Pk.Projectile(100, player, 3, monster, 10, 10, 11, 10, 900), 4100);
            Apply(w, Pk.Projectile(101, player, 3, other, 10, 10, 12, 10, 1000), 4200);
            Apply(w, Pk.Impact(100, player, 3, 11, 10, 1), 5000);
            Apply(w, Pk.Damage(player, monster, 1, 95, 100), 5010);
            Apply(w, Pk.Damage(player, other, 1, 98, 100), 5200);
            T.Eq(4200L, w.Self.AttackAnimMs, "overlapping projectile hits do not restart newer animation");
            Apply(w, Pk.Death(monster, player), 5300);
            Apply(w, Pk.Respawn(monster, 11, 10, 100, 100, 0), 5400);
            T.Check(m.AttackAnimMs < 0 && !m.Dead, "respawn clears old attack");
        }

        private static MonsterAnimState Model(params string[] clips)
            => new MonsterAnimState(GltfModel.Parse(Model3DTests.BuildGltf(clips), u => throw new IOException(u)));

        public static void Clips()
        {
            T.Check(MonsterAnimState.PreferRun(true, false, 6, false), "normal hero runs");
            T.Check(!MonsterAnimState.PreferRun(true, false, 3.5f, false), "walk lower threshold");
            T.Check(MonsterAnimState.PreferRun(true, false, 3.5f, true), "run hysteresis");
            T.Check(MonsterAnimState.PreferRun(false, false, 6, false), "fast ground monster runs");
            T.Check(!MonsterAnimState.PreferRun(false, true, 9, false), "flying monster not forced to run");
            MonsterAnimState st = Model("Idle", "Walk", "Run", "Sword_Attack", "Sword_Attack2", "Spell1", "Spell2", "Bow_Draw", "Bow_Shoot", "HitReact", "Death");
            AnimInput s = new AnimInput { NowMs = 1000, AttackStartMs = -100000, HitStartMs = -100000, AttackMs = 520, Walking = true, Running = true };
            T.Eq(AnimRole.Run, st.Choose(ref s), "run chosen");
            st.RunStride = 4.8f; s.Walked = 2.4;
            T.Near(0.5, st.TimeOf(AnimRole.Run, ref s), 1e-5, "distinct run stride");
            s.Running = false; T.Eq(AnimRole.Walk, st.Choose(ref s), "slow movement walk");
            s.AttackStartMs = 950; s.AlternateAttack = true;
            T.Eq(AnimRole.AttackAlt, st.Choose(ref s), "alternate attack");
            s.AttackKind = 1; T.Eq(AnimRole.SkillAttack, st.Choose(ref s), "skill release");
            s.AttackKind = 2; T.Eq(AnimRole.RangedAttack, st.Choose(ref s), "ranged release");
            s.HitStartMs = 980; s.HeavyHit = false;
            T.Eq(AnimRole.RangedAttack, st.Choose(ref s), "normal hit does not cancel attack");
            s.HeavyHit = true; T.Eq(AnimRole.Hit, st.Choose(ref s), "heavy hit short visual priority");
            s.NowMs = 1120; T.Eq(AnimRole.RangedAttack, st.Choose(ref s), "resume attack elapsed phase");
            s.Casting = true; s.BasicWindup = true; T.Eq(AnimRole.Windup, st.Choose(ref s), "bow windup");
            s.BasicWindup = false; T.Eq(AnimRole.Cast, st.Choose(ref s), "cast protected");
            s.Dead = true; T.Eq(AnimRole.Death, st.Choose(ref s), "death wins");
            MonsterAnimState fallback = Model("Idle", "Walk", "Bite_Front");
            s.Dead = s.Casting = false; s.AttackStartMs = s.HitStartMs = -100000; s.Running = true;
            T.Eq(AnimRole.Walk, fallback.Choose(ref s), "missing Run falls back");
            s.AttackStartMs = s.NowMs; s.AttackKind = 2;
            T.Eq(AnimRole.Attack, fallback.Choose(ref s), "missing ranged clip falls back");
        }
    }
}
