"""Source checks and SQLite relational migration fixture, not MySQL partition execution."""
import calendar
import datetime as dt
import re
import sqlite3
import unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
read=lambda p:(ROOT/p).read_text(encoding="utf-8-sig")
P=read("GameServer/LogServer/LogDbPartitionPlan.cs")
M=read("DatabaseMigrator/LogDb/LogDbPartitionMaintenance.cs")
CLI=read("DatabaseMigrator/LogDb/LogDbCommands.Dispatch.cs")
class Partition(unittest.TestCase):
    def test_exact_tables_and_policy(self):
        rows=re.findall(r'new\("([a-z_]+)","([A-Za-z]+)",(true|false)\)',P)
        expected=re.findall(r'CREATE TABLE IF NOT EXISTS ([a-z_]+_logs) \(',read("DatabaseMigrator/Schema/Log/002_EconomyLogs.sql"))
        self.assertEqual(set(x[0] for x in rows),set(expected))
        self.assertEqual([x[0] for x in rows if x[2]=="true"],["gold_logs"])
        self.assertEqual(len(rows),10)
        self.assertIn("p_before",P);self.assertIn("p_future",P)
        self.assertIn("d.AddDays(1):d.AddMonths(1)",P)
        self.assertIn("PARTITION BY RANGE COLUMNS (occurred_utc)",P)
    def test_guard_and_retention(self):
        for s in ("ExpectedDatabase","scope_kind,group_id,schema_version","GET_LOCK(@name,0)",
                  "VerifySource","VerifyShadow","Source projection/envelope conflict",
                  "Shadow content mismatch","source!=shadow","Canonical EventId registry must remain unpartitioned",
                  "SET SESSION TRANSACTION READ ONLY","estimated-rows","e.result='Rejected' AND p.result=3"):
            self.assertIn(s,M)
        self.assertIn('args[5]=="--apply"&&args[6]=="--offline"',CLI)
        self.assertNotRegex(P+M,r"(?i)\b(?:DROP TABLE|TRUNCATE TABLE|DROP PARTITION|DELETE FROM)\b")
        self.assertIn("REORGANIZE PARTITION p_future",P)
        self.assertIn("TO `{t.Backup}`",P)
        self.assertIn("LogDbPartitionPlan.AuxiliaryTables",read("DatabaseMigrator/LogDb/LogDbProvisioner.cs"))
    def test_offline_shadow_content(self):
        c=sqlite3.connect(":memory:");self.addCleanup(c.close)
        c.executescript("""
            CREATE TABLE log_events(event_id TEXT PRIMARY KEY, occurred_utc TEXT NOT NULL, payload_hash BLOB NOT NULL);
            CREATE TABLE gold_logs(event_id TEXT PRIMARY KEY,occurred_utc TEXT NOT NULL,delta INTEGER,reference_id INTEGER);
            CREATE TABLE gold_logs_el14_part(event_id TEXT,occurred_utc TEXT,delta INTEGER,reference_id INTEGER,PRIMARY KEY(event_id,occurred_utc));
            INSERT INTO log_events VALUES('e','2027-01-01',X'01');
            INSERT INTO gold_logs VALUES('e','2027-01-01',10,NULL);
            INSERT INTO gold_logs_el14_part SELECT * FROM gold_logs;
        """)
        def matches():
            n=c.execute("SELECT COUNT(*) FROM gold_logs").fetchone()[0]
            m=c.execute("SELECT COUNT(*) FROM gold_logs_el14_part").fetchone()[0]
            invalid=c.execute("""SELECT COUNT(*) FROM gold_logs a LEFT JOIN gold_logs_el14_part b
                ON a.event_id=b.event_id AND a.occurred_utc=b.occurred_utc
                WHERE b.event_id IS NULL OR NOT(a.delta IS b.delta) OR NOT(a.reference_id IS b.reference_id)""").fetchone()[0]
            return n==m and invalid==0
        self.assertTrue(matches())
        c.execute("UPDATE gold_logs_el14_part SET delta=11")
        self.assertFalse(matches())
        c.execute("UPDATE gold_logs_el14_part SET delta=10,reference_id=3")
        self.assertFalse(matches())
        c.execute("UPDATE gold_logs_el14_part SET reference_id=NULL,occurred_utc='2027-01-02'")
        self.assertFalse(matches())
        c.execute("UPDATE gold_logs_el14_part SET occurred_utc='2027-01-01'")
        self.assertTrue(matches())
        c.execute("INSERT INTO gold_logs_el14_part VALUES('e','2027-01-02',10,NULL)")
        self.assertFalse(matches()) # composite PK alone doesn't provide global EventId uniqueness
        with self.assertRaises(sqlite3.IntegrityError):
            c.execute("INSERT INTO log_events VALUES('e','2027-01-02',X'02')")
    def test_runtime_registry_before_projection(self):
        s=read("GameServer/LogServer/MySqlLogStore.cs")
        self.assertLess(s.index("Event ID payload conflict"),s.index("await InsertEconomyAsync"))
        self.assertLess(s.index("await InsertEconomyAsync"),s.index("UPDATE log_file_checkpoints SET byte_offset"))
        self.assertIn("ON DUPLICATE KEY UPDATE event_id=event_id",s)
        self.assertIn("ADD PRIMARY KEY (event_id,occurred_utc)",P)
    def test_boundary_design_reference(self):
        # Calendar reference fixture; actual C# implementation has its own runnable test project.
        start=dt.date(2028,2,28);end=dt.date(2028,3,2)
        days=[start+dt.timedelta(days=i) for i in range((end-start).days)]
        self.assertEqual([d.strftime("p%Y%m%d") for d in days],["p20280228","p20280229","p20280301"])
        self.assertEqual(calendar.monthrange(2028,2)[1],29)
        self.assertIn("start=new DateOnly(start.Year,start.Month,1)",P)
        self.assertIn("end.Day!=1",P)
        self.assertIn("2000",P);self.assertIn("400",P)
if __name__=="__main__":unittest.main(verbosity=2)
