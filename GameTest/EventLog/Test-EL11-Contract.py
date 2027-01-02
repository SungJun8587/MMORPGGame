"""Portable static contract checks (not a substitute for running .NET/MySQL)."""
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CORE = ROOT / "Library/Core/EventLog"
LOG = ROOT / "GameServer/LogServer"
read = lambda p: p.read_text(encoding="utf-8-sig")
ROUTES = {
    "Gold": ("GOLD", "gold_logs", 200, 200, 1),
    "RedDiamond": ("RED_DIAMOND", "red_diamond_logs", 210, 200, 3),
    "BlueDiamond": ("BLUE_DIAMOND", "blue_diamond_logs", 220, 200, 2),
    "Equipment": ("EQUIPMENT", "equipment_logs", 300, 300, None),
    "EquipmentEnhance": ("EQUIPMENT_ENHANCE", "equipment_enhance_logs", 310, 310, None),
    "EquipmentUpgrade": ("EQUIPMENT_UPGRADE", "equipment_upgrade_logs", 320, 320, None),
    "EquipmentOption": ("EQUIPMENT_OPTION", "equipment_option_logs", 330, 330, None),
    "EquipmentSocket": ("EQUIPMENT_SOCKET", "equipment_socket_logs", 340, 340, None),
    "EquipmentState": ("EQUIPMENT_STATE", "equipment_state_logs", 350, 350, None),
    "Item": ("ITEM", "item_logs", 400, 400, None),
}

def enum(text, name):
    body = re.search(r"public enum " + name + r"(?:\s*:\s*\w+)?\s*\{([^}]+)\}", text, re.S).group(1)
    pairs = re.findall(r"(\w+)\s*=\s*(\d+)", body)
    assert len(pairs) == len([x for x in body.split(",") if x.strip()]), name
    assert len({int(v) for _, v in pairs}) == len(pairs), name
    return {k: int(v) for k, v in pairs}

class Contract(unittest.TestCase):
    def test_legacy_codes_and_game_currency_ids(self):
        text = read(CORE / "EventModels.cs")
        for name, legacy in {
            "EventCategory": "Account Auth Session Currency",
            "EventKind": "RegistrationSucceeded RegistrationFailed LoginSucceeded LoginFailed Connected Disconnected CurrencyDeposit CurrencyWithdraw ZoneEntered ZoneExited",
            "EventResult": "Success InvalidCredentials DuplicateAccount Rejected Error Normal Timeout NetworkLost ServerShutdown Unknown Busy RateLimited InvalidInput InvalidToken TokenExpired Disabled AlreadyAuthenticated ProtocolError LocalClosed RemoteClosed",
            "AuthMethod": "Password Token Ticket",
            "CurrencyReason": "QuestReward MonsterDrop ShopPurchase Trade AdminAdjustment Compensation Other",
        }.items():
            values = enum(text, name)
            for n, k in enumerate(legacy.split()):
                self.assertEqual(values[k], n)
        currency = enum(read(CORE / "Enums/EconomyEnums.cs"), "CurrencyType")
        viewer = read(ROOT / "GameViewer/Core/Protocol/ExpPacket.cs")
        for k in ("Gold", "BlueDiamond", "RedDiamond"):
            self.assertEqual(currency[k], int(re.search(r"uint "+k+r"\s*=\s*(\d+)", viewer).group(1)))

    def test_routes_sql_and_projection_columns(self):
        fmt = read(CORE / "EventLogFormat.cs")
        code = read(LOG / "EconomySql.cs")
        sql = read(ROOT / "DatabaseMigrator/Schema/Log/002_EconomyLogs.sql")
        cat = enum(read(CORE / "EventModels.cs"), "EventCategory")
        common = read(LOG / "MySqlLogStore.cs").split("(string Column, object? Value)[] common = [",1)[1].split("];",1)[0]
        common_cols = set(re.findall(r'\("([a-z_]+)",',common))
        self.assertEqual(len(common_cols),14)
        for category,(prefix,table,cc,kind,cid) in ROUTES.items():
            self.assertIn(f'EventCategory.{category} => "{prefix}"',fmt)
            self.assertEqual(cat[category],cc)
            self.assertIn('"'+table+'"',code)
            body = re.search(r"CREATE TABLE IF NOT EXISTS "+table+r" \((.*?)\) ENGINE=InnoDB;",sql,re.S).group(1)
            self.assertIn(f"category = {cc} AND event_kind = {kind}",body)
            self.assertIn("FOREIGN KEY (event_id) REFERENCES log_events(event_id)",body)
            self.assertIn("INDEX ix_transaction (transaction_id)",body)
            if cid: self.assertIn(f"currency_type = {cid}",body)
            projection = (code.split("CurrencyMovement c =>",1)[1].split("EquipmentMovement m =>",1)[0] if cid
                else code.split('new("'+table+'", [',1)[1].split("]),",1)[0])
            detail_cols = set(re.findall(r'\("([a-z_]+)",',projection))
            ddl_cols = set(re.findall(r"^  (\w+) (?:CHAR|DATETIME|BIGINT|INT|TINYINT|SMALLINT|BOOLEAN)",body,re.M))
            self.assertEqual(ddl_cols,common_cols | detail_cols, table)

    def test_shared_file_format_and_version(self):
        fmt = read(CORE / "EventLogFormat.cs")
        for f in (CORE/"EventFileWriter.cs",CORE/"EventFileRecovery.cs",LOG/"FileCollector.cs"):
            self.assertIn("EventLogFormat.",read(f))
        self.assertIn("e.Economy is null ? 1 : 2",fmt)
        self.assertIn("JsonIgnoreCondition.WhenWritingNull",read(CORE/"EventModels.cs"))
        self.assertIn("UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow",fmt)
        self.assertIn("allowIntegerValues: false",fmt)
        self.assertIn("JsonRequired",read(CORE/"Models/EconomyChange.cs"))

    def test_transaction_order_and_migration(self):
        store = read(LOG / "MySqlLogStore.cs")
        self.assertLess(store.index("Event ID payload conflict"),store.index("await InsertEconomyAsync"))
        self.assertLess(store.index("await InsertEconomyAsync"),store.index("UPDATE log_file_checkpoints SET"))
        self.assertLess(store.index("UPDATE log_file_checkpoints SET"),store.index("await tx.CommitAsync"))
        self.assertIn("s.GroupId != options.GroupId",store)
        self.assertIn("Group LogDB requires economy migration 002",store)
        sql=read(ROOT / "DatabaseMigrator/Schema/Log/002_EconomyLogs.sql")
        self.assertEqual(len(re.findall(r"CREATE TABLE IF NOT EXISTS ",sql)),11)
        self.assertNotRegex(sql,r"(?im)^\s*(ALTER|DROP|TRUNCATE|DELETE)\s")
        self.assertGreater(sql.index("INSERT INTO log_schema_features"),sql.index("CREATE TABLE IF NOT EXISTS item_logs"))
        self.assertIn("scope_kind = 'Group' AND group_id > 0",sql)

if __name__ == "__main__":
    unittest.main(verbosity=2)
