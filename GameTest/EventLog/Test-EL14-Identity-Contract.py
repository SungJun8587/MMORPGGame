"""Static integration and SQLite-adapted relational fixture; not MySQL execution."""
import re
import sqlite3
import unittest
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
read=lambda p:p.read_text(encoding="utf-8-sig")
SQL=ROOT/"GameServer/Persistence/Operations/EL14_EconomyIdentity.sql"

def fixture_sql():
    # Translate only physical MySQL syntax to SQLite for relational constraints.
    # This is not a MySQL dialect validation or a runtime implementation test.
    s="\n".join(line for line in read(SQL).splitlines() if not line.lstrip().startswith("--"))
    s=s.replace("BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY","INTEGER PRIMARY KEY AUTOINCREMENT")
    s=s.replace("IF(retired_ledger_id IS NULL,1,NULL)","CASE WHEN retired_ledger_id IS NULL THEN 1 ELSE NULL END")
    s=re.sub(r"UNIQUE KEY \w+\(","UNIQUE(",s)
    s=re.sub(r"^\s*INDEX \w+\([^)]*\),\n","",s,flags=re.M)
    s=s.replace(" ENGINE=InnoDB","")
    return s

class IdentityTests(unittest.TestCase):
    def db(self):
        conn=sqlite3.connect(":memory:")
        self.addCleanup(conn.close)
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("CREATE TABLE economy_save_ledger(ledger_id INTEGER PRIMARY KEY)")
        conn.executemany("INSERT INTO economy_save_ledger VALUES(?)",[(1,),(2,),(3,),(4,)])
        conn.executescript(fixture_sql())
        conn.execute("INSERT INTO economy_equipment_registry VALUES(1,7,1)")
        conn.execute("INSERT INTO economy_equipment_registry VALUES(2,7,1)")
        conn.commit()
        return conn

    def add(self,c,group=1,origin=1,ledger=1):
        return c.execute("""INSERT INTO economy_equipment_unit(group_id,char_id,category,slot,tier,origin,created_ledger_id,equipped)
                             VALUES(?,7,1,0,1,?,?,0)""",(group,origin,ledger)).lastrowid

    def test_relational_active_identity_and_reacquisition(self):
        c=self.db()
        first=self.add(c)
        with self.assertRaises(sqlite3.IntegrityError): self.add(c)
        other=self.add(c,2)
        self.assertNotEqual(first,other)
        c.execute("UPDATE economy_equipment_unit SET equipped=1 WHERE unit_id=?",(first,))
        self.assertEqual(c.execute("SELECT unit_id FROM economy_equipment_unit WHERE group_id=1 AND active_key=1").fetchone()[0],first)
        c.execute("UPDATE economy_equipment_unit SET retired_ledger_id=2,equipped=0 WHERE unit_id=?",(first,))
        second=self.add(c,origin=2,ledger=3)
        self.assertGreater(second,first)
        self.assertEqual(c.execute("SELECT origin,retired_ledger_id FROM economy_equipment_unit WHERE unit_id=?",(first,)).fetchone(),(1,2))
        self.assertEqual(c.execute("SELECT origin,retired_ledger_id FROM economy_equipment_unit WHERE unit_id=?",(second,)).fetchone(),(2,None))

    def test_relational_save_version_unique_and_atomic_rollback(self):
        c=self.db()
        c.execute("INSERT INTO economy_save_identity VALUES(1,7,10,1,1,?,1)",(b"a"*32,))
        c.commit()
        with self.assertRaises(sqlite3.IntegrityError):
            c.execute("INSERT INTO economy_save_identity VALUES(1,7,10,1,1,?,2)",(b"b"*32,))
        c.rollback()
        with self.assertRaises(sqlite3.IntegrityError):
            with c:
                self.add(c,origin=2,ledger=2)
                c.execute("INSERT INTO economy_save_identity VALUES(1,7,10,1,1,?,2)",(b"b"*32,))
        self.assertEqual(c.execute("SELECT COUNT(*) FROM economy_equipment_unit").fetchone()[0],0)
        self.assertEqual(c.execute("SELECT ledger_id FROM economy_save_identity").fetchone()[0],1)

    def test_relational_group_scope_and_invalid_fields(self):
        c=self.db()
        c.execute("INSERT INTO economy_identity_scope VALUES(1,1,1)")
        with self.assertRaises(sqlite3.IntegrityError): c.execute("INSERT INTO economy_identity_scope VALUES(2,2,1)")
        with self.assertRaises(sqlite3.IntegrityError): c.execute("INSERT INTO economy_equipment_unit(group_id,char_id,category,slot,tier,origin,created_ledger_id,equipped) VALUES(1,7,1,5,1,1,1,0)")
        with self.assertRaises(sqlite3.IntegrityError): self.add(c,3)
        unit=self.add(c)
        with self.assertRaises(sqlite3.IntegrityError): c.execute("UPDATE economy_equipment_unit SET retired_ledger_id=2,equipped=1 WHERE unit_id=?",(unit,))

    def test_existing_save_receipts_and_single_transaction(self):
        s=read(ROOT/"GameServer/Persistence.MySql/MySqlPlayerStore.cs")
        s=s[s.index("private async Task<IReadOnlyDictionary<ulong, PlayerSaveResult>> SaveBatchCoreAsync"):]
        self.assertLess(s.index("FOR UPDATE"),s.index("_economyAudit.CaptureAsync"))
        self.assertLess(s.index("PlayerSavePayloadHash.CompareReceipt"),s.index("_economyAudit.CaptureAsync"))
        self.assertLess(s.index("_economyAudit.CaptureAsync"),s.index("MySqlDb.ExecuteBatchAsync"))
        self.assertIn("journalOperationId,payloadHash,t",s)
        audit=read(ROOT/"GameServer/Persistence.MySql/EconomySaveAudit.cs")
        self.assertIn("MMORPG_ECONOMY_IDENTITY_ENABLED",audit)
        self.assertIn("Economy identity requires outbox enabled",audit)
        self.assertIn("state.OwnershipEpoch != 0",audit)
        self.assertIn("SaveTransactionIdentity.Create(_source.GroupId",audit)
        self.assertLess(audit.index("INSERT INTO economy_save_ledger"),audit.index("BindSaveAsync"))
        self.assertLess(audit.index("BindSaveAsync"),audit.index("_identity.ApplyAsync"))
        self.assertIn("InsertEnvelopeAsync(conn,tx,version,e,ct)",audit)
        self.assertIn("INSERT INTO economy_event_outbox",audit)

    def test_registry_fail_closed_and_baseline(self):
        s=read(ROOT/"GameServer/Persistence.MySql/EconomyIdentityRegistry.cs")
        self.assertIn("active.Count != before.Count",s)
        self.assertIn("worn!=x.Value.Equipped",s)
        self.assertIn("Offline review required",s)
        self.assertIn("EquipmentHoldingOperation.Baseline",s)
        self.assertIn("EquipmentHoldingOperation.Acquired",s)
        self.assertIn("EquipmentHoldingOperation.Retired",s)
        self.assertIn("EquipmentHoldingOperation.WearChanged",s)
        self.assertNotIn("DELETE FROM",s)
        self.assertNotIn("ON DUPLICATE KEY UPDATE",s)

    def test_v4_isolated_payload_and_relay(self):
        model=read(ROOT/"Library/Core/EventLog/EventModels.cs")
        fmt=read(ROOT/"Library/Core/EventLog/EventLogFormat.cs")
        self.assertIn("EquipOwnership = 510",model)
        self.assertIn("JsonIgnoreCondition.WhenWritingNull)] EquipmentOwnershipAudit? EquipmentOwnership = null",model)
        self.assertIn('EventCategory.EquipOwnership => "EQUIP_OWNERSHIP"',fmt)
        self.assertIn("e.EquipmentOwnership is not null ? 4",fmt)
        self.assertIn("env.EventVersion is not (2 or 4)",read(ROOT/"GameServer/LogServer/OutboxRelay.cs"))
        self.assertIn("if (e.Economy != null) await InsertEconomyAsync",read(ROOT/"GameServer/LogServer/MySqlLogStore.cs"))
        helper=read(ROOT/"Library/Core/EventLog/Models/EquipmentOwnershipAudit.cs")
        self.assertIn("e.Gameplay != null",helper)
        self.assertIn("WriteUInt64BigEndian",helper)
        self.assertIn("EquipmentHoldingOperation.Baseline or EquipmentHoldingOperation.Acquired",helper)

if __name__=="__main__":
    unittest.main(verbosity=2)
