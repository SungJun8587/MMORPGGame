# DS03 current table audit

Table | Public present fields | Excluded present fields
---|---|---
Accessory | AttackPermille, DefensePermille, ExpPermille, HpPermille, Kind, MeritPermille, MpPermille, SpeedPermille, Tier | Name
Attendance | Days, Desc, Id, Name, Title | —
AttendanceReward | Count, CurrencyId, Day, EventId, ItemId | —
Block | H, R, Type, W, X, Y, ZoneId | —
Boss | EnrageAfterMs, EnrageStatusId, Id, MonsterId, Name | —
BossAction | — | BossId, Count, DelayMs, MonsterId, Phase, Seq, SkillId, SpreadRadius, Target, Trigger, Type
BossPhase | BossId, EnterStatusId, HpBelowPercent, Phase | EnterHealPercent, TransitionMs
CombatPower | DefenseWeight, MaxHpWeight, OffenseWeight | MaxMpWeight, RegenWeight, SkillWeight
Consumable | HeroExp, HpHeal, Id, Material, MpHeal, Name, NoSlot, PetExp, Teleport | CooldownGroup, CooldownMs, HotStatusId, StatusId
Currency | Id, MaxAmount, Name | Paid
DropGroup | — | ChancePermille, GroupId, Kind, MaxCount, MinCount, RefId, Rolls, Tier
Equip | AttackPermille, DefensePermille, HpPermille, MpPermille, Slot, Tier | Name
Hero | Attack, AttackIntervalMs, AttackRange, Defense, Id, MaxHp, MaxMp, Name, Speed | HpRegen, MpRegen
HeroSkill | HeroId, Price, PriceCurrencyId, SkillId, Slot, UnlockLevel | —
Level | ExpToNext, Level | StatPercent
Monster | AggroRange, Attack, AttackIntervalMs, AttackRange, Defense, Id, MaxHp, Name, RespawnMs, Speed | AssistRange, DropGroupId, LeashRange, SkillId
MonsterCurrency | — | ChancePermille, CurrencyId, MaxAmount, MinAmount, MonsterId
MonsterExp | — | Exp, MonsterId
Npc | Done, Id, Intro, Kind, Look, MinLevel, Name, PetTier, Ready, Thanks, Title, TooLow, X, Y, ZoneId | —
Package | CurrencyId, Desc, Id, MinLevel, Name, Price | —
PackageReward | Count, CurrencyId, ItemId, Level, No, PackageId | —
PetFood | — | Exp, ItemId
PetLevel | ExpToNext, Level | BonusPermille, StatPercent
PetTier | Attack, AttackIntervalMs, DefenseBonusPermille, HpBonusPermille, Name, Price, PriceCurrencyId, Tier, UnlockLevel | —
Quest | Category, Done, GiverNpcId, Id, MinLevel, Name, PrereqId, Repeat, Skippable, Story, Summary | —
QuestObjective | Count, Kind, No, QuestId, Radius, Target, TargetId, Text, Tip, X, Y, ZoneId | —
QuestReward | Count, CurrencyId, EquipSlot, EquipTier, HeroExp, ItemId, No, QuestId | —
Rank | Merit, MinLevel, Name, Rank | AttackPermille, DefensePermille, HpPermille
RankRule | — | BossMeritMultiplier, MeritExpDivisor
Shop | CurrencyId, DailyLimit, Id, ItemId, Price | —
Skill | Angle, CastTimeMs, CooldownMs, DamagePercent, FlatDamage, FlatHeal, HealPercent, Id, MaxTargets, MpCost, Name, ProjectileSpeed, Radius, Range, Shape, StatusId, Target | KnockbackDistance, TauntMs, ThreatBonusPercent
Spawn | Count, MonsterId, Radius, X, Y, ZoneId | —
Status | AttackPercent, DamagePercent, DefensePercent, DurationMs, FlatHeal, Id, Kind, Name, SpeedPercent, Target, TickMs | FlatDamage, HealPercent
ZoneLink | — | —
ZoneRule | MinLevel, Terrain, ZoneId | AllowDuel, AllowPvp
