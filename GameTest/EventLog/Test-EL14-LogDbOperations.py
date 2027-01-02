"""Source contracts plus reference fixtures; no MySQL/.NET/Windows execution."""
import hashlib,json,tempfile,unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
def read(p):return (ROOT/p).read_text(encoding='utf-8-sig')
class Operations(unittest.TestCase):
    def test_scope_and_status(self):
        s=read('DatabaseMigrator/LogDb/LogDbOperations.cs')
        for token in ['ValidateTarget(t.Options,root,false,true)','SELECT DATABASE(),singleton,scope_kind,group_id,schema_version','NumericLogProjection.IsReadyAsync','NumericPartitionPolicy.Target(table.Daily,today,14,3)','EXTEND REQUIRED','NOT APPLIED','per.CancelAfter(TimeSpan.FromSeconds(45))']:
            self.assertIn(token,s)
    def test_journal_and_write_guard(self):
        s=read('DatabaseMigrator/LogDb/LogDbCommands.cs')
        self.assertIn('StartJournal(serverRoot,opt',s);self.assertIn('journal?.Complete(result==0)',s)
        o=read('DatabaseMigrator/LogDb/LogDbOperations.cs')
        for t in ['"STARTED"','"SUCCEEDED":"FAILED"','SchemaHash()','f.Flush(true)','AcquireOffline(root','a[^2]!="--apply"','a[^1]!="--offline"','Stack.lock']:
            self.assertIn(t,o)
        self.assertLess(o.index('AcquireOffline(root'),o.index('await LogDbBackup.Create'))
    def test_backup_restore_guards(self):
        s=read('DatabaseMigrator/LogDb/LogDbBackup.cs')
        for t in ['--single-transaction','--skip-add-drop-table','--skip-triggers','manifest.pending','SHA256.HashDataAsync','FileShare.Read','m.Group!=t.Group','m.Database!=t.Database','m.Port!=t.Port','--local-infile=0','GET_LOCK(@key,0)','MYSQL_PWD','await Number(db,Objects,ct)!=0','await LogDbOperations.VerifyScope(db,t,ct)']:
            self.assertIn(t,s)
        self.assertLess(s.index('await Validate(t,dir,sql,ct)'),s.index('await Run(p,sql,Stream.Null,ct)'))
        self.assertNotIn('DROP DATABASE',s)
    def test_checksum_fixture(self):
        with tempfile.TemporaryDirectory() as tmp:
            p=Path(tmp)/'database.sql';p.write_bytes(b'CREATE TABLE log_scope(id INT);')
            manifest={'group':1,'database':'log_group01','bytes':p.stat().st_size,'sha':hashlib.sha256(p.read_bytes()).hexdigest()}
            def valid(g,db):return g==manifest['group'] and db==manifest['database'] and p.stat().st_size==manifest['bytes'] and hashlib.sha256(p.read_bytes()).hexdigest()==manifest['sha']
            self.assertTrue(valid(1,'log_group01'));self.assertFalse(valid(2,'log_group01'))
            p.write_bytes(p.read_bytes().replace(b'INT',b'BIT'))
            self.assertFalse(valid(1,'log_group01'))
    def test_account_guard(self):
        s=read('DatabaseMigrator/LogDb/LogDbOperations.cs')
        for t in ['CREATE USER ','IDENTIFIED BY @pw','SHOW GRANTS FOR CURRENT_USER','WITH GRANT OPTION','SELECT, INSERT, UPDATE','role is not ("writer" or "reader")','user.UserID==dba.UserID','Required connection missing']:
            self.assertIn(t,s)
        self.assertNotIn('ALTER USER',s);self.assertNotIn('REVOKE ',s)
    def test_ui_and_wrappers(self):
        u=read('GameTool/App/DatabaseDiagnosticsDialog.cs')
        self.assertIn('Invoke-DatabaseManager.ps1',u);self.assertNotIn('--logdb-status-all',u);self.assertIn('new LogDbAdministrationDialog',u)
        d=read('GameTool/App/LogDbAdministrationDialog.cs')
        self.assertIn('offline.Checked',d);self.assertIn('MessageBoxButtons.YesNo',d)
        for name in ['Invoke-LogDbOperations','Invoke-LogDbMigration']:
            self.assertIn('-ExecutionPolicy Bypass',read('GameTool/Scripts/Server/Database/'+name+'.bat'))
        self.assertIn('-ExecutionPolicy Bypass',read('DatabaseMigrator/Remove-LegacyLogDbSources.bat'))
if __name__=='__main__':unittest.main(verbosity=2)
