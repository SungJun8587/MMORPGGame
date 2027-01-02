"""Static wiring and SQLite-adapted SQL fragment checks; not C# / MySQL execution."""
import json
import re
import sqlite3
import unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
read=lambda p:(ROOT/p).read_text(encoding="utf-8-sig")
S=read("GameTool/Services/EventLogBrowserService.cs")
U=read("GameTool/App/EventLogBrowserDialog.cs")
class Browser(unittest.TestCase):
    def test_safety(self):
        for needle in ('_READONLY_CONNECTION','SET SESSION TRANSACTION READ ONLY','settings.AllowLoadLocalInfile=false',
                       'settings.Pooling=false','settings.SslMode!=MySqlSslMode.VerifyFull','settings.UserID,target.WriterUser',
                       'reader.GetInt32(3)!=target.GroupId','settings.Database,target.Database',
                       'command.Parameters.AddWithValue','TimeSpan.FromDays(31)','f.PageSize is <1 or >100'):
            self.assertIn(needle,S)
        self.assertNotRegex(S,r'(?i)\b(?:INSERT INTO|DELETE FROM|UPDATE log_|DROP TABLE)\b')
        self.assertNotIn('ex.Message',U[U.index('private async Task<bool> ExecuteAsync'):])
        self.assertIn('history.Clear()',U)
        self.assertIn('TimeSpan.FromSeconds(25)',U)
        self.assertIn('running.Cancel()',U)
        self.assertIn('GameTool/Services/EventLogBrowserService.cs',read("GameTest/EventLogBrowserTests/EventLogBrowserTests.csproj"))
    def test_wiring(self):
        self.assertIn('new EventLogBrowserDialog(FindRepositoryRoot())',read("GameTool/App/ToolHome.cs"))
        self.assertIn('Core.EventLog.csproj',read("GameTool/GameTool.csproj"))
        self.assertIn('UnsafeRelaxedJsonEscaping',S)
        self.assertIn('현재 페이지 동일 거래·자산 증가 반복',S)
        self.assertIn('GAMETOOL_MYSQL',S)
        self.assertIn('FormatPayload(r.Payload)',U)
    def db(self):
        db=sqlite3.connect(':memory:'); self.addCleanup(db.close)
        db.execute('CREATE TABLE log_events(event_id TEXT PRIMARY KEY,group_id INT,character_id INT,channel_id INT,occurred_utc TEXT,payload TEXT)')
        db.execute('CREATE TABLE log_save_reason_evidence(event_id TEXT,group_id INT,character_id INT,channel_id INT,ownership_epoch INT,save_revision INT,base_revision INT,stage INT,before_hash TEXT,after_hash TEXT,transaction_id TEXT,ledger_id INT)')
        return db
    def add(self,db,event,stage,group=1,char=7,channel=1,base=1,after=5,revision=2,time='2027-01-01'):
        payload={'Event':{'SaveReason':{'Before':[{'Amount':1}],'After':[{'Amount':after}], 'Actions':[{'CorrelationId':'corr1','Reason':'MonsterReward'},{'CorrelationId':'corr2','Reason':'QuestReward'}] if stage==1 else []}}}
        db.execute('INSERT INTO log_events VALUES(?,?,?,?,?,?)',(event,group,char,channel,time,json.dumps(payload)))
        db.execute('INSERT INTO log_save_reason_evidence VALUES(?,?,?,?,?,?,?,?,?,?,?,?)',(event,group,char,channel,3,revision,base,stage,'hash1','hash2','tx' if stage==2 else None,4))
    def link_query(self,db,cursor=None):
        # Extract the C# raw SQL join and exact exclusion predicates; adapt JSON_TABLE to SQLite JSON1.
        join=re.search(r'from="""\s*(log_save_reason_evidence c.*?)\s*""";',S,re.S).group(1)
        join=re.sub(r"CROSS JOIN JSON_TABLE\(.*?\) a","CROSS JOIN json_each(ce.payload,'$.Event.SaveReason.Actions') a",join,flags=re.S)
        where=re.search(r'where.AddRange\(new\[\]\{(.*?)\}\);',S,re.S).group(1)
        conditions=re.findall(r'"([^"]+)"',where)
        conditions+=['e.group_id=@group','e.character_id=@character','e.occurred_utc>=@from','e.occurred_utc<@to']
        args={'group':1,'character':7,'from':'2026-12-31','to':'2027-01-02','limit':1}
        if cursor:
            conditions+=['(e.occurred_utc<@cursorUtc OR (e.occurred_utc=@cursorUtc AND (e.event_id<@cursorId OR (e.event_id=@cursorId AND a.key+1<@cursorAction))))']
            args.update(cursorUtc=cursor[0],cursorId=cursor[1],cursorAction=cursor[2])
        sql='SELECT e.occurred_utc,e.event_id,a.key+1 FROM '+join+' WHERE '+' AND '.join(conditions)+' ORDER BY e.occurred_utc DESC,e.event_id DESC,a.key DESC LIMIT @limit'
        return db.execute(sql,args).fetchall()
    def test_linked_order_cursor_scope_conflicts(self):
        db=self.db();self.add(db,'c',1); self.assertEqual(self.link_query(db),[])
        self.add(db,'g',2); first=self.link_query(db)[0];self.assertEqual(first,('2027-01-01','g',2))
        second=self.link_query(db,first)[0];self.assertEqual(second,('2027-01-01','g',1))
        self.assertEqual(self.link_query(db,second),[])
        self.add(db,'otherGroup',1,group=2);self.assertEqual(self.link_query(db)[0],first)
        self.add(db,'conflict',1,base=0);self.assertEqual(self.link_query(db),[])
    def test_linked_exact_arrays(self):
        db=self.db();self.add(db,'c',1);self.add(db,'g',2,after=6);self.assertEqual(self.link_query(db),[])
    def test_event_keyset(self):
        self.assertIn('e.event_id<@cursorId',S)
        self.assertIn('e.occurred_utc DESC,e.event_id DESC',S)
        self.assertIn('e.occurred_utc>=@from',S)
        self.assertNotIn(' OFFSET ',S)
        db=self.db()
        for event,group in [('a',1),('b',1),('z',2)]:self.add(db,event,2,group=group)
        q='SELECT event_id FROM log_events WHERE group_id=@group AND occurred_utc>=@from AND occurred_utc<@to'
        args={'group':1,'from':'2026-12-31','to':'2027-01-02','cursorUtc':'2027-01-01','cursorId':'b'}
        self.assertEqual(db.execute(q+' ORDER BY occurred_utc DESC,event_id DESC LIMIT 1',args).fetchall(),[('b',)])
        self.assertEqual(db.execute(q+' AND (occurred_utc<@cursorUtc OR (occurred_utc=@cursorUtc AND event_id<@cursorId)) ORDER BY occurred_utc DESC,event_id DESC LIMIT 1',args).fetchall(),[('a',)])
if __name__=='__main__':unittest.main(verbosity=2)
