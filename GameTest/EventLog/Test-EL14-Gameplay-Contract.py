"""Source-contract checks for opt-in gameplay observations (not .NET execution)."""
import json
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
ZONE = ROOT / "GameServer/ZoneServer"
CORE = ROOT / "Library/Core/EventLog"
LOG = ROOT / "GameServer/LogServer"
read = lambda p: p.read_text(encoding="utf-8-sig")

class GameplayContract(unittest.TestCase):
    def test_all_content_hooks(self):
        expected = {
            "BattleZone.cs": {"MonsterReward", "GroundPickup"},
            "BattleZone.Shop.cs": {"ShopPurchase"},
            "BattleZone.Package.cs": {"PackagePurchase", "PackageClaim"},
            "BattleZone.Quest.cs": {"QuestReward"},
            "BattleZone.Attendance.cs": {"AttendanceReward"},
            "BattleZone.Growth.cs": {"GrowthReward"},
            "BattleZone.Mail.cs": {"MailClaim"},
            "BattleZone.Items.cs": {"ItemUse"},
            "BattleZone.Teleport.cs": {"TeleportItem"},
            "BattleZone.Enhance.cs": {"EquipmentEnhance", "EquipmentUpgrade"},
            "BattleZone.Equip.cs": {"EquipmentWear", "AdminEquipmentGrant", "AdminEquipmentWear", "MonsterReward"},
            "BattleZone.Accessory.cs": {"AccessoryWear", "MonsterReward"},
            "BattleZone.Admin.cs": {"AdminCurrency", "AdminItem"},
            "BattleZone.Bag.cs": {"BagExpand"},
            "BattleZone.Pets.cs": {"PetPurchase"},
            "BattleZone.Skills.cs": {"SkillPurchase"},
        }
        found = {}
        for p in ZONE.glob("BattleZone*.cs"):
            reasons = re.findall(r"using var gameplayAudit = BeginGameplayAudit\([^\n]+GameplayActionReason\.(\w+)", read(p))
            if reasons:
                self.assertEqual(len(reasons), len(set(reasons)), p.name)
                found[p.name] = set(reasons)
        self.assertEqual(expected, found)
        self.assertEqual(sum(map(len,found.values())), 24)

    def test_scope_before_mutation_and_nested_quest_boundary(self):
        for file, reason, mutation in [
            ("BattleZone.Shop.cs","ShopPurchase","player.Inventory.TryAdd"),
            ("BattleZone.Enhance.cs","EquipmentEnhance","player.Inventory.TryRemove(row.StoneItemId"),
            ("BattleZone.Enhance.cs","EquipmentUpgrade","player.Inventory.TryRemove(row.PieceItemId"),
            ("BattleZone.Items.cs","ItemUse","player.Inventory.TryRemove(itemId"),
            ("BattleZone.Teleport.cs","TeleportItem","player.Inventory.TryRemove(itemId"),
            ("BattleZone.Admin.cs","AdminCurrency","player.Wallet[id] ="),
            ("BattleZone.Admin.cs","AdminItem","player.Inventory.TryAdd(id"),
            ("BattleZone.cs","GroundPickup","player.Inventory.TryAdd(item.ItemId"),
        ]:
            s = read(ZONE/file)
            self.assertLess(s.index("GameplayActionReason."+reason),s.index(mutation),file)
        for file, reason in [("BattleZone.cs","GroundPickup"),("BattleZone.cs","MonsterReward"),
                             ("BattleZone.Items.cs","ItemUse"),("BattleZone.Teleport.cs","TeleportItem")]:
            s=read(ZONE/file).split("GameplayActionReason."+reason,1)[1]
            self.assertLess(s.index("gameplayAudit?.Dispose()"),s.index("QuestCount("))

    def test_opt_in_and_no_mutation(self):
        cfg=json.loads(read(ROOT/"GameServer/Config/ServerDefaults.json"))
        self.assertIs(cfg["EventLogging"]["GameplayObservationsEnabled"],False)
        bridge=read(ROOT/"GameServer/GameCommon/ZoneCommon/ServerEventLogging.cs")
        self.assertIn('options.GameplayObservationsEnabled && role == "ZoneServer" && scope != null',bridge)
        self.assertIn("EventResult.Normal",bridge)
        self.assertIn("writer.TryWrite(value, out var receipt)",bridge)
        capture=read(ZONE/"BattleZone.GameplayAudit.cs")
        self.assertIn("!ServerEventLogging.GameplayEnabled || player.OwnershipEpoch == 0",capture)
        self.assertIn("if (assets.Count == 0 && equipment.Count == 0) return;",capture)
        self.assertIn("if (finished) return;",capture)
        self.assertNotRegex(capture,r"player\.\w+(?:\[[^\]]+\])?\s*=(?!=)")
        self.assertNotIn("SaveNow(",capture)
        self.assertNotIn("EquipmentInstanceId",capture)
        self.assertIn("player.MutationRevision",capture)
        self.assertIn("player.SaveRevision",capture)

    def test_version_and_isolation(self):
        fmt=read(CORE/"EventLogFormat.cs")
        model=read(CORE/"EventModels.cs")
        observation=read(CORE/"Models/GameplayObservation.cs")
        self.assertIn('EventCategory.GameplayAction => "GAMEPLAY"',fmt)
        self.assertIn("e.Gameplay is not null ? 3 : e.Economy is null ? 1 : 2",fmt)
        self.assertIn("source.Role != EventServerRole.ZoneServer || source.GroupId <= 0",fmt)
        self.assertIn("GameplayAction = 500",model)
        self.assertIn("GameplayObserved = 500",model)
        self.assertIn("JsonIgnoreCondition.WhenWritingNull)] GameplayObservation? Gameplay = null",model)
        self.assertIn("e.Economy is not null",observation)
        self.assertIn("e.Result != EventResult.Normal",observation)
        self.assertIn("!assets.Add((a.Kind, a.Id))",observation)
        self.assertIn("!fields.Add((d.Field, d.Index))",observation)
        self.assertIn("EventCategory.GameplayAction",read(LOG/"FileCollector.cs"))
        self.assertIn("if (e.Economy != null) await InsertEconomyAsync",read(LOG/"MySqlLogStore.cs"))
        self.assertNotIn("InsertGameplay",read(LOG/"MySqlLogStore.cs"))

    def test_gameplay_csharp_fixtures_present(self):
        s=read(LOG/"EconomySelfTest.cs")
        for name in ("v3 observation route","reject mixing committed and observed",
                     "reject no-change observation","reject duplicate observed asset",
                     "v3 collection preserves v2 count","v3 replay deduplicated","v2 serialization omits observation"):
            self.assertIn(name,s)

if __name__ == "__main__":
    unittest.main(verbosity=2)
