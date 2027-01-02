"""Static contracts and independent filesystem/retention references; not C# execution."""
import hashlib, json, tempfile, unittest, shutil
from pathlib import Path
from datetime import date,timedelta
ROOT=Path(__file__).resolve().parents[2]
def read(p):return (ROOT/p).read_text(encoding='utf-8-sig')
S='GameTool/Services/EventLogStorageManager.cs'
class Storage(unittest.TestCase):
    def test_inventory_limits_and_scope(self):
        s=read(S)
        for v in ['MaxFiles=20000','MaxDirectories=5000','Inside(roots[i].Root,roots[j].Root)','FileAttributes.ReparsePoint',
                  'targets.Any(t=>t.GroupId==m.GroupId&&t.Database==m.Database)','ReadManifestAsync(d.Path,ct)','f.Length','AvailableFreeSpace']:
            self.assertIn(v,s)
    def test_db_readonly(self):
        s=read(S)
        self.assertIn('OpenReadOnlyAsync(target,ct)',s);self.assertIn('information_schema.TABLES',s);self.assertIn('TABLE_SCHEMA=DATABASE()',s)
        self.assertNotRegex(s,r'(?i)\b(DELETE FROM|DROP PARTITION|UPDATE log_events|TRUNCATE TABLE)\b')
    def test_policy_validation_atomic_backup(self):
        s=read(S);p=read('Library/Core/EventLog/LogRetentionPolicy.cs')
        for v in ['LogRetentionPolicy.Parse','snapshot.Hash','FileMode.CreateNew','stream.Flush(true)','File.Replace(temp,path,backup)','ReadBounded(backup']:
            self.assertIn(v,s)
        self.assertLess(s.index('stream.Flush(true)'),s.index('File.Replace(temp,path,backup)'))
        self.assertIn('CheckUnique(doc.RootElement)',p)
        self.assertIn('AllowFileQuarantine&&!p.Enabled',p)
    def test_cleanup_contract(self):
        s=read(S)
        for v in ['CacheName.IsMatch','IndexBytes=458880','"ELIX"u8','bytes.AsSpan(40,32)','preview.Candidates.Contains(c)',
                  'InspectCache(c.Path,preview.Days,DateTime.UtcNow)!=c','FileShare.None','File.Move(c.Path,move,false)','Digest(ReadBounded(move,IndexBytes))!=c.Hash','File.Delete(move)','DriveType.Fixed']:
            self.assertIn(v,s)
        self.assertLess(s.index('Digest(ReadBounded(move,IndexBytes))!=c.Hash'),s.index('File.Delete(move)'))
        self.assertNotIn('File.Delete(c.Path)',s)
    def test_ui_confirmation_and_existing_entry(self):
        s=read('GameTool/App/EventLogStorageDialog.cs')
        for v in ['PreviewCleanup','ApplyCleanup','MessageBoxButtons.YesNo','SavePolicy(original,json','LogArchiveSearch.SearchAsync','result.Cancelled']:
            self.assertIn(v,s)
        self.assertIn('new EventLogStorageDialog(config.Text,audit.Text)',read('GameTool/App/LogServerOperationsDialog.cs'))
    def test_reference_policy_and_change(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'LogRetention.json';p.write_text('{"Defaults":{"GoldDays":90},"Groups":{"1":{"GoldDays":45}}}')
            old=p.read_bytes();digest=hashlib.sha256(old).digest()
            backup=p.with_suffix('.bak');shutil.copyfile(p,backup)
            data=json.loads(old);data['Groups']['1']['GoldDays']=60;p.write_text(json.dumps(data))
            self.assertEqual(backup.read_bytes(),old);self.assertNotEqual(digest,hashlib.sha256(p.read_bytes()).digest())
            self.assertEqual(date(2027,1,1)-timedelta(days=60),date(2026,11,2))
    def test_reference_safe_cleanup(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'cache.idx';p.write_bytes(b'cache');before=hashlib.sha256(p.read_bytes()).digest()
            p.write_bytes(b'changed');self.assertNotEqual(hashlib.sha256(p.read_bytes()).digest(),before)
            self.assertTrue(p.exists())
            other=Path(d)/'source.jsonl';other.write_bytes(b'log')
            stage=Path(d)/'cache.cleanup';p.rename(stage)
            self.assertEqual(stage.read_bytes(),b'changed');stage.rename(p)
            self.assertEqual(other.read_bytes(),b'log')
if __name__=='__main__':unittest.main()
