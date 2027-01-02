"""Source contracts plus executable gzip/SHA256/SQLite reference tests; not MySQL or C# integration."""
from pathlib import Path
from datetime import date,timedelta
import gzip,hashlib,json,sqlite3,tempfile,unittest
ROOT=Path(__file__).resolve().parents[2]
def read(n):return (ROOT/n).read_text(encoding='utf-8-sig')
def digest(b):return hashlib.sha256(b).hexdigest()
class RetentionArchive(unittest.TestCase):
    def test_default_and_group_policy(self):
        p=json.loads(read('GameServer/Config/LogRetention.json'))
        self.assertFalse(p['Enabled']);self.assertFalse(p['AllowFileQuarantine'])
        self.assertEqual(p['Defaults'],dict(GoldDays=90,OtherMonths=12,AuditFileDays=30))
        s=read('Library/Core/EventLog/LogRetentionPolicy.cs')
        for token in ['UnmappedMemberHandling.Disallow','Duplicate retention key','GoldDays??baseline.GoldDays','OtherMonths??baseline.OtherMonths','AuditFileDays??baseline.AuditFileDays','Groups.Count>1024','AllowFileQuarantine&&!p.Enabled']:
            self.assertIn(token,s)
    def test_calendar_and_candidate_guard(self):
        today=date(2028,3,1)
        self.assertEqual(today-timedelta(days=30),date(2028,1,31))
        # end-exclusive eligibility means the cutoff boundary is retained.
        cutoff=today-timedelta(days=30)
        self.assertTrue(date(2028,1,31)<=cutoff)
        self.assertFalse(date(2028,2,1)<=cutoff)
        s=read('GameServer/LogServer/LogDbArchive.cs')
        self.assertIn('i=1;i<layout.Length-1',s)
        self.assertIn('if(to<=cutoff)',s)
        self.assertIn('layout.SequenceEqual(LogDbPartitionPlan.Boundaries',s)
        self.assertIn('NumericLogProjection.IsReadyAsync',s)
    def test_db_archive_data_and_no_delete(self):
        s=read('GameServer/LogServer/LogDbArchive.cs')
        terms=['BeginTransactionAsync(IsolationLevel.RepeatableRead,true','long expected=','long legacyCount=','long numericCount=','long receiptCount=','long matched=','if(expected!=legacyCount','ExportAsync(db,tx','await tx.CommitAsync','WriteManifestAsync']
        self.assertEqual([s.index(t) for t in terms],sorted(s.index(t) for t in terms))
        for token in ['canonical.jsonl.gz','receipt.jsonl.gz','legacy.jsonl.gz','numeric.jsonl.gz','Receipt','r.payload_hash=e.payload_hash','NumericProjectionColumns.Details','Source/export row count mismatch','LogDbReadAccess.Open(opt,ct,true)']:
            self.assertIn(token.lower(),s.lower())
        self.assertNotRegex(s,r'(?i)\b(?:DROP TABLE|DROP PARTITION|TRUNCATE|DELETE FROM|INSERT INTO)\b')
    def test_archive_manifest_and_roundtrip_guards(self):
        s=read('GameServer/LogServer/ArchiveSafety.cs')
        for token in ['RequireAbsent','ReparsePoint','SafeJoin','PlainHash','CompressedHash','length>file.PlainBytes','lines!=file.Rows','FileMode.CreateNew','File.Move(temp,path,false)','m.Files.Length!=4']:
            self.assertIn(token,s)
        self.assertLess(s.index('foreach(var f in manifest.Files)await VerifyDataAsync'),s.index('File.Move(temp,path,false)'))
    def test_quarantine_and_restore_guard_order(self):
        s=read('GameServer/LogServer/AuditFileArchive.cs')
        q=s[s.index('internal static async Task QuarantineAsync'):s.index('internal static async Task RestoreAsync')]
        for token in ['!policy.Enabled||!policy.AllowFileQuarantine','ReadVerifiedAsync','ReadCheckpointAsync','MatchManifest','RequireAge','RequireAbsent(destination)','RequireSourceAsync','File.Move(source,destination,false)','HashFileAsync(destination']:
            self.assertIn(token,q)
        terms=['ReadVerifiedAsync','ReadCheckpointAsync','MatchManifest','RequireSourceAsync','File.Move(source,destination,false)']
        self.assertEqual([q.index(t) for t in terms],sorted(q.index(t) for t in terms))
        self.assertNotIn('File.Delete(source)',s)
        r=s[s.index('internal static async Task RestoreAsync'):]
        self.assertIn('RequireAbsent(dest)',r);self.assertIn('Restore hash mismatch',r);self.assertIn('File.Move(temporary,dest,false)',r)
        p=read('GameServer/LogServer/Program.cs')
        self.assertIn('"--quarantine-audit-file"=>args.Length==7&&args[5]=="--apply"&&args[6]=="--offline"',p)
        self.assertIn('"--restore-audit-file"=>args.Length==5&&args[3]=="--apply"&&args[4]=="--offline"',p)
    def test_actual_gzip_archive_reference(self):
        original='{"EventId":"abc","사유":"골드"}\n'.encode()
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp);source=root/'source.jsonl';source.write_bytes(original)
            archived=root/'archive.gz'
            with gzip.open(archived,'wb') as f:f.write(source.read_bytes())
            meta={'bytes':len(original),'plain_sha256':digest(original),'gzip_sha256':digest(archived.read_bytes()),'rows':1}
            def verify():
                if digest(archived.read_bytes())!=meta['gzip_sha256']:return False
                restored=gzip.decompress(archived.read_bytes())
                return len(restored)==meta['bytes'] and digest(restored)==meta['plain_sha256'] and restored.count(b'\n')==meta['rows']
            self.assertTrue(verify())
            quarantine=root/'quarantined.jsonl';source.rename(quarantine)
            self.assertFalse(source.exists());self.assertEqual(quarantine.read_bytes(),original)
            source.write_bytes(gzip.decompress(archived.read_bytes()))
            self.assertEqual(source.read_bytes(),original)
            archived.write_bytes(archived.read_bytes()+b'changed')
            self.assertFalse(verify())
            self.assertEqual(quarantine.read_bytes(),original)
    def test_relational_source_reconciliation_reference(self):
        db=sqlite3.connect(':memory:')
        db.executescript("""
        CREATE TABLE raw(id TEXT PRIMARY KEY,grp INT,hash TEXT,day TEXT);
        CREATE TABLE receipt(logid INT PRIMARY KEY,id TEXT UNIQUE,grp INT,hash TEXT,day TEXT);
        CREATE TABLE legacy(id TEXT PRIMARY KEY,delta INT);
        CREATE TABLE numeric(logid INT PRIMARY KEY,delta INT);
        INSERT INTO raw VALUES('a',1,'h','2027-01-01');
        INSERT INTO receipt VALUES(100,'a',1,'h','2027-01-01');
        INSERT INTO legacy VALUES('a',100);
        INSERT INTO numeric VALUES(100,100);
        """)
        def counts():
            counts=[db.execute('SELECT COUNT(*) FROM '+t).fetchone()[0] for t in ('raw','receipt','legacy','numeric')]
            matched=db.execute('SELECT COUNT(*) FROM raw e JOIN receipt r ON e.id=r.id AND e.grp=r.grp AND e.hash=r.hash AND e.day=r.day JOIN legacy p ON e.id=p.id JOIN numeric n ON n.logid=r.logid AND n.delta=p.delta').fetchone()[0]
            return len(set(counts+[matched]))==1
        self.assertTrue(counts())
        db.execute('UPDATE numeric SET delta=99')
        self.assertFalse(counts())
        db.execute('UPDATE numeric SET delta=100');db.execute("INSERT INTO receipt VALUES(101,'b',2,'x','2027-01-01')")
        self.assertFalse(counts())
    def test_gametool_preview_readonly(self):
        panel=read('GameTool/App/LogServerMonitorPanel.cs')
        service=read('GameTool/Services/LogServerMonitorService.cs')
        for token in ['보존 정책 · 아카이브 후보','LogRetention.json','후보 · 삭제 불가','ReadDetailsAsync(target,path,local,ct.Token,policy)']:
            self.assertIn(token,panel)
        for token in ['retentionPolicy.ForGroup','partition_name NOT IN','LIMIT 20001','p_before','p_future']:
            self.assertIn(token,service)
        self.assertNotRegex(service,r'(?i)\b(?:DROP PARTITION|DELETE FROM|ALTER TABLE)\b')
if __name__=='__main__':unittest.main(verbosity=2)
