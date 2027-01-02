"""Source contracts plus actual filesystem/SQLite reference fixtures. Not a WinForms/MySQL test."""
from pathlib import Path
import hashlib,json,sqlite3,tempfile,unittest,uuid
from datetime import datetime,timezone,timedelta
ROOT=Path(__file__).resolve().parents[2]
def read(n):return (ROOT/n).read_text(encoding='utf-8-sig')
class Monitor(unittest.TestCase):
    def test_integrates_existing_menu(self):
        home=read('GameTool/App/ToolHome.cs')
        dialog=read('GameTool/App/LogServerOperationsDialog.cs')
        self.assertEqual(home.count('Add("LogServer 운영 관리"'),1)
        for token in ['new LogServerMonitorPanel','실행 계획 · 프로세스','수집 모니터링','CreatePlanAsync','StartAsync','StopAsync']:
            self.assertIn(token,dialog)
    def test_telemetry_only_after_commit_and_no_check_write(self):
        c=read('GameServer/LogServer/FileCollector.cs')
        self.assertLess(c.index('if (!await store.CommitAsync'),c.index('committed?.Invoke'))
        program=read('GameServer/LogServer/Program.cs')
        self.assertIn('if(!checkOnly)health=CollectorHealth.TryCreate',program)
        self.assertIn('health?.RecordCommit(lines,bytes)',program)
        h=read('GameServer/LogServer/CollectorHealth.cs')
        for token in ['FileShare.None','FileMode.CreateNew','File.Move(temp,path,true)','PeriodicTimer','CollectorHealthPhase.Stopped','CollectorHealthPhase.Faulted','ReparsePoint','options.ExpectedDatabase']:
            self.assertIn(token,h)
        self.assertNotIn('ConnectionStringEnvironment',h)
    def test_readonly_database_and_ui_bounds(self):
        s=read('GameTool/Services/LogServerMonitorService.cs')
        for token in ['OpenReadOnlyAsync(target,ct)','log_file_checkpoints','information_schema.tables','information_schema.partitions','WHERE table_schema=DATABASE()','LIMIT 257','Chunk(128)','cmd.Parameters.AddWithValue','MaxFiles=2000, MaxEntries=20000','TimeSpan.FromSeconds(5)','MatchPlan','ExpectedDatabase','log_host','log_port']:
            self.assertIn(token,s)
        self.assertNotRegex(s,r'(?i)\b(?:INSERT INTO|UPDATE log_|DELETE FROM|DROP TABLE|ALTER TABLE)\b')
        p=read('GameTool/App/LogServerMonitorPanel.cs')
        for token in ['Interval=3000','reading?.Cancel()','TimeSpan.FromSeconds(45)','ReadDetailsAsync(target,path,local','CollectorHealthContract.LinesPerSecond','healthReading?.Cancel()']:
            self.assertIn(token,p)
        self.assertNotIn('ReadDetailsAsync',p[p.index('private async Task RefreshHealthAsync'):p.index('private async Task ReadAsync')])
    def test_contract_freshness_and_rate_reference(self):
        s=read('Library/Core/EventLog/CollectorHealthSnapshot.cs')
        for token in ['s.GroupId==group','s.Database==database','s.RunId!=Guid.Empty','Freshness=TimeSpan.FromSeconds(15)','previous.RunId!=current.RunId','current.CommittedLines<previous.CommittedLines','seconds>60']:
            self.assertIn(token,s)
        now=datetime(2027,1,1,tzinfo=timezone.utc)
        def rate(old,new):
            elapsed=(new[1]-old[1]).total_seconds()
            if old[0]!=new[0] or new[2]<old[2] or not 0<elapsed<=60:return None
            return (new[2]-old[2])/elapsed
        self.assertEqual(rate(('a',now,10),('a',now+timedelta(seconds=3),40)),10)
        self.assertIsNone(rate(('a',now,10),('b',now+timedelta(seconds=3),40)))
        self.assertIsNone(rate(('a',now,10),('a',now+timedelta(seconds=3),5)))
        self.assertIsNone(rate(('a',now,10),('a',now,10)))
    def test_path_identity_and_checkpoint_model(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            run=root/'Group01'/'ZoneServer'/'Channel01-Zone01-Instance01'/('Run-'+uuid.uuid4().hex)
            run.mkdir(parents=True)
            paths=[run/(f'GOLD_20270101_{i:04}.jsonl') for i in range(4)]
            for p in paths:p.write_bytes(b'x'*100)
            db=sqlite3.connect(':memory:')
            db.execute('CREATE TABLE checkpoints(id BLOB PRIMARY KEY,path TEXT,total INT,offset INT,complete INT)')
            rel=lambda p:p.relative_to(root).as_posix()
            key=lambda p:hashlib.sha256(rel(p).encode()).digest()
            db.executemany('INSERT INTO checkpoints VALUES(?,?,?,?,?)',[(key(paths[0]),rel(paths[0]),100,100,1),(key(paths[1]),rel(paths[1]),100,20,0),(key(paths[2]),rel(paths[2]),90,90,1)])
            states=[]
            for p in paths:
                row=db.execute('SELECT path,total,offset,complete FROM checkpoints WHERE id=?',(key(p),)).fetchone()
                if row is None:states.append('missing')
                elif row[0]!=rel(p) or row[1]!=p.stat().st_size:states.append('conflict')
                elif row[3]:states.append('complete')
                else:states.append('partial')
            self.assertEqual(states,['complete','partial','conflict','missing'])
            self.assertNotEqual(key(paths[0]),hashlib.sha256(rel(paths[0]).replace('Group01','Group02').encode()).digest())
    def test_atomic_snapshot_reference(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=Path(tmp)/'LogServer.Group01.health.json'
            temp=path.with_suffix('.tmp')
            snapshot={'Version':1,'GroupId':1,'Database':'logs','RunId':uuid.uuid4().hex,'CommittedLines':100}
            temp.write_text(json.dumps(snapshot));temp.replace(path)
            self.assertEqual(json.loads(path.read_text()),snapshot)
            self.assertFalse(temp.exists())
if __name__=='__main__':unittest.main(verbosity=2)
