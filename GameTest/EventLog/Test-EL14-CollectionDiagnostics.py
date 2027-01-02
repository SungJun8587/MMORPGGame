"""Source contracts and executable reference fixtures; not a compiled C#/MySQL test."""
from pathlib import Path
import hashlib, sqlite3, tempfile, unittest
from datetime import datetime, timedelta, timezone
ROOT=Path(__file__).resolve().parents[2]
def read(p): return (ROOT/p).read_text(encoding='utf-8-sig')
class CollectionDiagnostics(unittest.TestCase):
    def test_readonly_and_bounds(self):
        s=read('GameTool/Services/EventLogCollectionDiagnostics.cs')
        for token in ['OpenReadOnlyAsync(target,ct)','BeginTransactionAsync(IsolationLevel.RepeatableRead,true,ct)','MatchPlan(new[]{target},plan,root)','Chunk(128)','SampleLimit=500','MaxReverse=500','MaxHashFile=16L*1024*1024','MaxHashTotal=64L*1024*1024','remaining=f.Bytes','ReadAsync(buffer.AsMemory(0,1),ct)','ct.ThrowIfCancellationRequested()','WHERE r.group_id=@group','WHERE e.group_id=@group','r.created_utc>=@from','e.occurred_utc>=@from','log_file_checkpoints','SHA256','r.payload_hash=e.payload_hash']:
            self.assertIn(token,s)
        self.assertNotRegex(s,r'(?i)\b(?:INSERT INTO|UPDATE log_|DELETE FROM|DROP TABLE|ALTER TABLE)\b')
        self.assertLess(s.index('await tx.CommitAsync'),s.index('long budget=MaxHashTotal'))
    def test_ui_integration(self):
        p=read('GameTool/App/LogServerMonitorPanel.cs')
        u=read('GameTool/App/EventLogCollectionDiagnosticsDialog.cs')
        self.assertIn('new EventLogCollectionDiagnosticsDialog',p)
        self.assertIn('targets.Take(16)',u)
        self.assertIn('TimeSpan.FromSeconds(45)',u)
        self.assertIn('TimeSpan.FromMinutes(5)',u)
        self.assertIn('active.Cancel()',u)
        self.assertIn('Distinct(StringComparer.Ordinal)',u)
    def test_time_reference(self):
        now=datetime(2027,1,2,tzinfo=timezone.utc)
        def classify(mtime,cp,clock=True):
            if not clock:return 'unknown'
            old=now-mtime>=timedelta(minutes=5)
            if cp is None:return 'missing' if old else 'pending'
            return 'stalled' if old and now-cp>=timedelta(minutes=5) else 'progress'
        self.assertEqual(classify(now-timedelta(minutes=5),None),'missing')
        self.assertEqual(classify(now-timedelta(seconds=299),None),'pending')
        self.assertEqual(classify(now-timedelta(days=1),now),'progress')
        self.assertEqual(classify(now-timedelta(days=1),now-timedelta(minutes=5)),'stalled')
        self.assertEqual(classify(now-timedelta(days=1),None,False),'unknown')
    def test_hash_same_length_mismatch(self):
        with tempfile.TemporaryDirectory() as d:
            f=Path(d)/'GOLD-20270101_0001.jsonl';f.write_bytes(b'abc\n');cp=hashlib.sha256(f.read_bytes()).digest()
            f.write_bytes(b'xyz\n')
            self.assertEqual(f.stat().st_size,4)
            self.assertNotEqual(cp,hashlib.sha256(f.read_bytes()).digest())
    def test_two_direction_reference(self):
        db=sqlite3.connect(':memory:')
        db.executescript('CREATE TABLE events(id TEXT PRIMARY KEY,grp INT,occurred INT,registered INT,hash TEXT);CREATE TABLE receipts(id TEXT PRIMARY KEY,grp INT,registered INT,hash TEXT);')
        db.executemany('INSERT INTO events VALUES(?,?,?,?,?)',[('late',1,1,1000,'a'),('missing',1,900,960,'b'),('cross',2,900,960,'c'),('mismatch',1,900,960,'d')])
        db.executemany('INSERT INTO receipts VALUES(?,?,?,?)',[('late',1,1000,'a'),('orphan',1,960,'a'),('cross',2,960,'c'),('mismatch',1,960,'wrong')])
        q=db.execute('SELECT r.id,e.id,e.hash=r.hash FROM receipts r LEFT JOIN events e ON r.id=e.id AND e.grp=1 WHERE r.grp=1 AND r.registered>=900 ORDER BY r.id').fetchall()
        self.assertEqual(q,[('late','late',1),('mismatch','mismatch',0),('orphan',None,None)])
        q=db.execute('SELECT e.id,r.id FROM events e LEFT JOIN receipts r ON e.id=r.id AND r.grp=1 WHERE e.grp=1 AND e.occurred>=900 ORDER BY e.id').fetchall()
        self.assertEqual(q,[('mismatch','mismatch'),('missing',None)])
if __name__=='__main__':unittest.main(verbosity=2)
