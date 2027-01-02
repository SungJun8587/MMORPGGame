"""Python reference scenarios and source contracts. No .NET/MySQL execution."""
import sqlite3, unittest, tempfile
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
def read(name): return (ROOT/name).read_text(encoding="utf-8-sig")
code=read("DatabaseMigrator/LogDb/LogRecovery.cs")
store=read("GameServer/LogServer/MySqlLogStore.cs")

class Recovery(unittest.TestCase):
    def setUp(self):
        self.db=sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.executescript("create table events(id text primary key,h text);create table cp(pos int);insert into cp values(77);")
    def batch(self,rows,expected,final=None):
        with self.db:
            if self.pos()!=expected: raise RuntimeError
            for identity,h in rows:
                self.db.execute("insert or ignore into events values(?,?)",(identity,h))
                if self.db.execute("select h from events where id=?",(identity,)).fetchone()!=(h,):raise ValueError
            if final!=None:self.db.execute("update cp set pos=?",(final,))
    def pos(self):return self.db.execute("select pos from cp").fetchone()[0]
    def count(self):return self.db.execute("select count(*) from events").fetchone()[0]
    def test_retry_after_failure(self):
        self.batch([('a','1')],77)
        with self.assertRaises(ValueError):self.batch([('b','2'),('a','3')],77,100)
        self.assertEqual((self.count(),self.pos()),(1,77))
        self.batch([('a','1'),('b','2')],77,100)
        self.assertEqual((self.count(),self.pos()),(2,100))
    def test_competing_cursor(self):
        with self.assertRaises(RuntimeError): self.batch([('a','1')],76,100)
        self.assertEqual(self.count(),0)
    def test_completed_replay(self):
        for _ in range(2):self.batch([('a','7'),('a','7')],77,77)
        self.assertEqual(self.count(),1)
    def test_restore_collision(self):
        with tempfile.TemporaryDirectory() as d:
            dest=Path(d)/'sealed.jsonl'
            dest.write_bytes(b'keep')
            with self.assertRaises(FileExistsError):dest.open('xb')
            self.assertEqual(dest.read_bytes(),b'keep')
        for t in ['FileMode.CreateNew','SHA256.HashDataAsync(output','File.Move(temp,destination,false)','restore && !p.Verified','ArchiveSafety.Outside']:self.assertIn(t,code)
    def test_preview_before_write(self):
        keys=['AcquireOffline(root','LogDbBackup.Lock','InspectAsync(scan','if (!apply)','token!=args','new Replay(writer','InspectAsync(opt,destination','journal!.Complete(true)']
        indexes=[code.index(x) for x in keys]
        self.assertEqual(indexes,sorted(indexes))
        self.assertIn('args[n+2]!="--offline"',code)
    def test_replay_durability(self):
        for t in ['(original ?? expected)','original == null || (offset == file.Length','CommitCoreAsync(file, expected, rows, null','FOR UPDATE']:self.assertIn(t,store)
        self.assertNotIn('DELETE FROM log_file_checkpoints',store+code)
    def test_scan_contract(self):
        for t in ['RepeatableRead,true','ReceiptMatch','ReadCheckpointAsync','seen.Count >= 500000','SequenceEqual(row.Hash)','reader.GetInt32(1)!=group','present.Values.Sum()','SequenceEqual(p.File.Hash)']:self.assertIn(t,code)
    def test_entry_points(self):
        for f in ['GameTool/App/LogRecoveryDialog.cs','GameTool/Scripts/Server/Database/Invoke-LogDbRecovery.ps1','DatabaseMigrator/LogDb/LogDbCommands.cs']:
            for mode in ['--recover-logdb','--recover-quarantine','--offline']:self.assertIn(mode,read(f))
if __name__=='__main__': unittest.main(verbosity=2)
