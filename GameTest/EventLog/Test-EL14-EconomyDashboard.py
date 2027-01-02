"""Source contracts plus SQLite-adapted aggregate/linked-evidence fixtures; not C# or MySQL execution."""
import json
import re
import sqlite3
import unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
read=lambda p:(ROOT/p).read_text(encoding="utf-8-sig")
S=read("GameTool/Services/EconomyDashboardService.cs")
U=read("GameTool/App/EconomyDashboardDialog.cs")
B=read("GameTool/Services/EventLogBrowserService.cs")
class Dashboard(unittest.TestCase):
    def test_safety_and_integration(self):
        for s in ["OpenReadOnlyAsync(r.Target,token)","IsolationLevel.RepeatableRead,true,token","cmd.Parameters.AddWithValue",
                  "r.Target.GroupId<=0","TimeSpan.FromDays(r.Bucket==Bucket.Hour?7:31)","LIMIT 201","LIMIT 101",
                  "CAST(p.delta AS DECIMAL(65,0))","e.event_version=2","p.result=0","@threshold>0"]:
            self.assertIn(s,S)
        self.assertIn("SET SESSION TRANSACTION READ ONLY",B)
        self.assertNotRegex(S,r"(?i)\b(?:INSERT INTO|DELETE FROM|UPDATE log_|DROP TABLE)\b")
        self.assertIn("new EconomyDashboardDialog(FindRepositoryRoot())",read("GameTool/App/ToolHome.cs"))
        self.assertIn("new EventLogBrowserDialog(root,r.Target.GroupId,r.FromUtc,r.ToUtc,id)",U)
        self.assertIn("TimeSpan.FromSeconds(60)",U)
        self.assertIn("running.Cancel()",U)
    def db(self):
        db=sqlite3.connect(":memory:");self.addCleanup(db.close)
        db.execute("CREATE TABLE log_events(event_id TEXT PRIMARY KEY,group_id INT,account_id INT,character_id INT,channel_id INT,occurred_utc TEXT,event_version INT,result TEXT,category TEXT,event_kind TEXT,payload TEXT)")
        for table in ["gold_logs","red_diamond_logs","blue_diamond_logs","item_logs"]:
            db.execute(f"CREATE TABLE {table}(event_id TEXT PRIMARY KEY,group_id INT,account_id INT,character_id INT,channel_id INT,occurred_utc TEXT,transaction_id TEXT,category INT,result INT,currency_type INT,item_id INT,delta INT,balance_before INT,balance_after INT,quantity_before INT,quantity_after INT,reason INT,flow_type INT)")
        db.execute("CREATE TABLE log_save_reason_evidence(event_id TEXT,group_id INT,character_id INT,channel_id INT,ownership_epoch INT,save_revision INT,base_revision INT,stage INT,before_hash TEXT,after_hash TEXT,transaction_id TEXT)")
        return db
    def add(self,db,id,delta,asset=1,group=1,version=2,channel=1,tx="tx",flow=5,before=100,after=None,date="2027-01-01 12:00",char=7,result="Success",item=99):
        table,category,code={1:("gold_logs","Gold",200),2:("blue_diamond_logs","BlueDiamond",220),3:("red_diamond_logs","RedDiamond",210),4:("item_logs","Item",400)}[asset]
        after=before+delta if after is None else after
        db.execute("INSERT INTO log_events VALUES(?,?,?,?,?,?,?,?,?,?,?)",(id,group,5,char,channel,date,version,result,category,"CurrencyMovement","{}"))
        db.execute(f"INSERT INTO {table} VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",(id,group,5,char,channel,date,tx,code,0,asset,item,delta,before,after,before,after,703,flow))
    def aggregate(self,db,asset=1,item=99,review=False,threshold=0):
        table,category,code={1:("gold_logs","Gold",200),2:("blue_diamond_logs","BlueDiamond",220),3:("red_diamond_logs","RedDiamond",210),4:("item_logs","Item",400)}[asset]
        # Same join, filters and aggregate meanings, translated for SQLite.
        from_sql=f" FROM {table} p JOIN log_events e ON e.event_id=p.event_id AND e.group_id=p.group_id AND e.channel_id=p.channel_id AND e.account_id=p.account_id AND e.character_id IS p.character_id AND e.occurred_utc=p.occurred_utc WHERE p.group_id=1 AND p.occurred_utc>='2027-01-01' AND p.occurred_utc<'2027-01-02' AND e.event_version=2 AND e.result='Success' AND e.category='{category}' AND p.category={code} AND p.result=0 AND "+(f"p.item_id={item}" if asset==4 else f"p.currency_type={asset}")
        gain="COALESCE(SUM(CASE WHEN p.delta>0 THEN p.delta ELSE 0 END),0)"
        consume="COALESCE(SUM(CASE WHEN p.delta<0 THEN -p.delta ELSE 0 END),0)"
        if review:
            return db.execute("SELECT p.transaction_id,"+gain+",SUM(CASE WHEN p.delta>0 THEN 1 ELSE 0 END) gain_rows,SUM(CASE WHEN p.balance_before+p.delta<>p.balance_after THEN 1 ELSE 0 END) arithmetic_errors"+from_sql+" GROUP BY p.transaction_id,p.account_id,p.character_id HAVING gain_rows>1 OR arithmetic_errors>0 OR (? > 0 AND "+gain+">=?) ORDER BY p.transaction_id",(threshold,threshold)).fetchall()
        return db.execute("SELECT "+gain+","+consume+",COALESCE(SUM(p.delta),0),COUNT(*),COUNT(DISTINCT p.transaction_id)"+from_sql).fetchone()
    def test_totals_no_mixing_or_observation(self):
        db=self.db();self.add(db,"a",100);self.add(db,"b",-40,tx="tx2")
        self.add(db,"red",300,asset=3);self.add(db,"blue",400,asset=2)
        self.add(db,"othergroup",500,group=2);self.add(db,"v3",700,version=3)
        self.add(db,"v5",800,version=5);self.add(db,"failed",900,result="Rejected")
        self.add(db,"later",1000,date="2027-01-02")
        self.assertEqual(self.aggregate(db),(100,40,60,2,2))
        self.assertEqual(self.aggregate(db,3),(300,0,300,1,1))
        self.assertEqual(self.aggregate(db,2),(400,0,400,1,1))
    def test_item_filter_and_empty_totals(self):
        db=self.db();self.add(db,"item",3,asset=4,item=99);self.add(db,"other",7,asset=4,item=100)
        self.assertEqual(self.aggregate(db,4,99),(3,0,3,1,1));self.assertEqual(self.aggregate(db,4,101),(0,0,0,0,0))
    def test_review_whole_range(self):
        db=self.db();self.add(db,"a",50);self.add(db,"b",60)
        self.add(db,"c",7,tx="bad",after=999);self.add(db,"d",1000,tx="large")
        self.add(db,"e",1,tx="normal");self.add(db,"f",1,tx="normal",group=2)
        self.assertEqual(self.aggregate(db,review=True,threshold=500),[("bad",7,1,1),("large",1000,1,0),("tx",110,2,0)])
        self.assertEqual(self.aggregate(db,review=True,threshold=0),[("bad",7,1,1),("tx",110,2,0)])
    def evidence(self,db,id,stage,group=1,base=1,after=10):
        actions=[{"Reason":"MonsterReward","CorrelationId":"a","Assets":[{"Kind":"Currency","Id":1,"Before":0,"After":10},{"Kind":"Currency","Id":3,"Before":0,"After":99}]},{"Reason":"ShopPurchase","CorrelationId":"b","Assets":[{"Kind":"Currency","Id":1,"Before":10,"After":0}]}] if stage==1 else []
        payload={"Event":{"SaveReason":{"Before":[{"Amount":0}],"After":[{"Amount":after}],"Actions":actions}}}
        db.execute("INSERT INTO log_events VALUES(?,?,?,?,?,?,?,?,?,?,?)",(id,group,5,7,1,"2027-01-01 12:00",5,"Success" if stage==2 else "Normal","SaveEvidence","SaveReasonCommitted" if stage==2 else "SaveReasonCandidate",json.dumps(payload)))
        db.execute("INSERT INTO log_save_reason_evidence VALUES(?,?,?,?,?,?,?,?,?,?,?)",(id,group,7,1,3,2,base,stage,"a","b","tx" if stage==2 else None))
    def query_evidence(self,db):
        join=re.search(r'FROM log_save_reason_evidence c\s+JOIN.*?AND a.asset_kind=@kind AND a.asset_id=@asset AND',S,re.S).group(0)
        # Retain the source matching/anti-join predicates. Translate JSON_TABLE nested rows to SQLite json_each.
        join=re.sub(r"CROSS JOIN JSON_TABLE\(ce.payload,.*?\)\) a","CROSS JOIN json_each(ce.payload,'$.Event.SaveReason.Actions') j CROSS JOIN json_each(j.value,'$.Assets') a",join,flags=re.S)
        join=join.replace("a.asset_kind","json_extract(a.value,'$.Kind')").replace("a.asset_id","json_extract(a.value,'$.Id')")
        delta="(json_extract(a.value,'$.After')-json_extract(a.value,'$.Before'))"
        sql="SELECT json_extract(j.value,'$.Reason'),SUM(CASE WHEN "+delta+">0 THEN "+delta+" ELSE 0 END),SUM(CASE WHEN "+delta+"<0 THEN -"+delta+" ELSE 0 END) "+join+" e.group_id=@group AND e.occurred_utc>='2027-01-01' AND e.occurred_utc<'2027-01-02' GROUP BY 1 ORDER BY 1"
        return db.execute(sql,{"group":1,"kind":"Currency","asset":1}).fetchall()
    def test_linked_evidence_not_added_and_conflicts(self):
        db=self.db();self.evidence(db,"c",1);self.assertEqual(self.query_evidence(db),[])
        self.evidence(db,"g",2);self.assertEqual(self.query_evidence(db),[("MonsterReward",10,0),("ShopPurchase",0,10)])
        self.assertEqual(self.aggregate(db),(0,0,0,0,0))
        self.evidence(db,"x",1,group=2);self.assertEqual(len(self.query_evidence(db)),2)
        self.evidence(db,"conflict",1,base=0);self.assertEqual(self.query_evidence(db),[])
if __name__=="__main__": unittest.main(verbosity=2)
