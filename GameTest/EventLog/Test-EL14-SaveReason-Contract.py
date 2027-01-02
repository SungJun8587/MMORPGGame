"""Source and SQLite relational/query fixture. Does not execute C# or MySQL."""
import json
import sqlite3
import re
import unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
read=lambda p:(ROOT/p).read_text(encoding="utf-8-sig")
SQL="DatabaseMigrator/Schema/Log/"
class SaveReason(unittest.TestCase):
    def db(self):
        c=sqlite3.connect(":memory:")
        self.addCleanup(c.close)
        c.execute("PRAGMA foreign_keys=ON")
        c.execute("CREATE TABLE log_events(event_id TEXT PRIMARY KEY,payload TEXT)")
        c.execute("CREATE TABLE log_scope(singleton INT,scope_kind TEXT,group_id INT)")
        c.execute("INSERT INTO log_scope VALUES(1,'Group',1)")
        s=read(SQL+"003_SaveReasonEvidence.sql")
        s=re.sub(r" CHARACTER SET ascii COLLATE ascii_bin","",s)
        s=re.sub(r"^\s*INDEX [^\n]*\n","",s,flags=re.M).replace(" ENGINE=InnoDB","")
        c.executescript(s)
        return c
    def add(self,c,id,stage,group=1,channel=1,epoch=9,base=2,revision=3,before=10,after=15,hashes=(b"a",b"b")):
        p={"Event":{"SaveReason":{"Before":[{"Amount":before}],"After":[{"Amount":after}],
            "Actions":[{"CorrelationId":"corr","Reason":"MonsterReward","Outcome":"Observed","ReferenceId":7,
                        "Assets":[{"Before":before,"After":after}]}] if stage==1 else []}}}
        c.execute("INSERT INTO log_events VALUES(?,?)",(id,json.dumps(p)))
        c.execute("INSERT INTO log_save_reason_evidence VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
                  (id,group,channel,7,epoch,base,revision,stage,*hashes,None if stage==1 else "tx",None if stage==1 else 4))
    def query(self,c):
        # Translate JSON_TABLE and MySQL JSON functions to SQLite JSON1; preserve join and anti-join.
        s=read(SQL+"Query_SaveReasonLinks.sql")
        s=s[s.index("SELECT c.group_id"):]
        s=re.sub(r"CROSS JOIN JSON_TABLE\(.*?\) a","CROSS JOIN json_each(ce.payload,'$.Event.SaveReason.Actions') a",s,flags=re.S)
        s=s.replace("a.action_index","(a.key+1)")
        for field,key in [("correlation_id","CorrelationId"),("reason","Reason"),("outcome","Outcome"),("reference_id","ReferenceId")]:
            s=s.replace("a."+field,"json_extract(a.value,'$."+key+"')")
        s=s.replace("CONCAT('$.Event.SaveReason.Actions[',(a.key+1)-1,'].Assets')","'$.Event.SaveReason.Actions[' || a.key || '].Assets'")
        return c.execute(s,{"group_id":1,"character_id":7}).fetchall()
    def test_pair_either_order_and_replay(self):
        for order in [(1,2),(2,1)]:
            c=self.db(); self.add(c,"first",order[0]); self.assertEqual(self.query(c),[])
            self.add(c,"second",order[1]); rows=self.query(c); self.assertEqual(len(rows),1)
            self.assertEqual(rows[0][6:8],("tx",4))
            c.execute("INSERT OR IGNORE INTO log_save_reason_evidence SELECT * FROM log_save_reason_evidence WHERE event_id='first'")
            self.assertEqual(len(self.query(c)),1)
    def test_no_match_on_scope_revision_or_amount_conflict(self):
        for kwargs in [{"group":2},{"channel":2},{"epoch":10},{"base":1},{"revision":4},{"after":16},{"hashes":(b"x",b"b")}]:
            c=self.db(); self.add(c,"candidate",1); self.add(c,"commit",2,**kwargs)
            self.assertEqual(self.query(c),[],kwargs)
    def test_ambiguous_stage_suppresses_match(self):
        for stage in (1,2):
            c=self.db(); self.add(c,"candidate",1); self.add(c,"commit",2)
            self.assertEqual(len(self.query(c)),1)
            self.add(c,"conflicting",stage,base=1)
            self.assertEqual(self.query(c),[])
    def test_atomic_source_paths(self):
        s=read("GameServer/Persistence.MySql/EconomySaveAudit.cs")
        self.assertIn("previousEpoch == state.OwnershipEpoch && previousRevision > 0",s)
        self.assertIn("SaveReasonStage.Committed,state.OwnershipEpoch,previousRevision",s)
        self.assertIn("transactionId,version",s)
        a=read("GameServer/LogServer/MySqlLogStore.cs")
        self.assertLess(a.index("await IndexSaveReasonAsync"),a.index("UPDATE log_file_checkpoints SET byte_offset"))
        self.assertIn("Event ID payload conflict",a)
        self.assertIn("if (e.Economy != null) await InsertEconomyAsync",a)
    def test_opt_in_and_bounded_chain_contract(self):
        cfg=json.loads(read("GameServer/Config/ServerDefaults.json"))
        self.assertFalse(cfg["EventLogging"]["SaveReasonEvidenceEnabled"])
        s=read("Library/Core/EventLog/Models/SaveReasonEvidence.cs")
        for expression in ["MaxActions = 64","MaxDeltas = 256","current.GetValueOrDefault((d.Kind,d.Id)) != d.Before",
                           "current.Count == After.Length","!ids.Add(action.CorrelationId)"]:
            self.assertIn(expression,s)
        t=read("GameServer/ZoneServer/ZoneSaveReasonTracker.cs")
        self.assertIn("observation.SaveRevisionBefore != revision",t)
        self.assertIn("proposed.ReplayMatches()",t)
        self.assertIn("actions.Clear(); deltas = 0; invalid = false",t)
if __name__=="__main__": unittest.main(verbosity=2)
