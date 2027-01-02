"""DBM06 offline contract checks; no live database, no destructive operations."""
import copy, hashlib, json, runpy, tempfile, unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
CFG=ROOT/'GameServer/Config'
DB=ROOT/'DatabaseMigrator'
S=ROOT/'GameTool/Scripts/Server/Database'
read=lambda p:p.read_text(encoding='utf-8-sig')
load=lambda p:json.loads(read(p))
planner=runpy.run_path(str(ROOT/'GameTool/Scripts/Server/Configuration/Plan-LogServer.py'))['plan']
class Integration(unittest.TestCase):
    def test_six_database_names(self):
        i=load(CFG/'Infrastructure.json');t=load(CFG/'ServerTopology.json')
        self.assertEqual(t['Global']['GlobalDB'],'GlobalDB')
        self.assertEqual(set(i['MySql']),{'GlobalDB','GlobalLogDB','GameDB01','GameDB02','LogDB01','LogDB02'})
        stores=i['MySql']
        self.assertTrue(all(k==v['Database'] for k,v in stores.items()))
        self.assertTrue(all(v['User'] for v in stores.values()))
        self.assertFalse(t['Groups'][1]['Enabled'])
    def test_world_three_and_disabled(self):
        with tempfile.TemporaryDirectory() as d:
            d=Path(d)
            i=load(CFG/'Infrastructure.json');t=load(CFG/'ServerTopology.json')
            i['MySql']['GameDB03']={**i['MySql']['GameDB02'],'Database':'GameDB03','User':'gamedb03','PasswordEnv':'MMO_GAME03_DB_PASSWORD'}
            t['Groups'].append({**copy.deepcopy(t['Groups'][1]),'GroupId':3,'GameDB':'GameDB03','LogDB':'LogDB03','Enabled':False})
            i['MySql']['LogDB03']={**i['MySql']['LogDB02'],'Database':'LogDB03','User':'logdb03','PasswordEnv':'MMO_LOG_GROUP03_PASSWORD'}
            for name,value in [('Infrastructure',i),('ServerTopology',t),('LogServer',load(CFG/'LogServer.json'))]:
                (d/(name+'.json')).write_text(json.dumps(value),encoding="utf-8")
            e=planner(d,str(d/'audit'),True)
            self.assertEqual([x['log_database'] for x in e],['GlobalLogDB','LogDB01','LogDB02','LogDB03'])
            self.assertEqual(e[-1]['game_database'],'GameDB03')
            self.assertEqual(len(planner(d,str(d/'audit'))),2)
    def test_managed_migration_hashes(self):
        p=load(DB/'Config/DatabaseMigrationPlan.json')
        self.assertEqual(p['account']['directory'],'Schema/Global')
        count=0
        for role in ('account','game'):
            for m in p[role]['scripts']:
                f=DB/m.get('directory',p[role]['directory'])/m['file']
                self.assertEqual(hashlib.sha256(read(f).encode()).hexdigest(),m['sha256'],f.name)
                count+=1
        self.assertEqual(count,46)
    def test_backup_before_drop_and_legacy_copy(self):
        s=read(DB/'LogDb/AllDatabases.cs')
        self.assertLess(s.index('Console.ReadLine()'),s.index('await BackupManager.Create(a.Store,backup,ct)'))
        self.assertLess(s.index('await LogDbBackup.Create(a.Log,backup,ct)'),s.index('"DROP DATABASE "'))
        self.assertIn('AcquireOffline',s)
        self.assertIn('Console.IsInputRedirected',s)
        self.assertIn('MySqlSchemaCase.ModeAsync(db,ct)',s)
        self.assertIn('MySqlSchemaCase.Matches(actual,name,mode)',s)
        helper=read(ROOT/'Library/Core/Data/MySqlSchemaCase.cs')
        for token in ('SELECT @@lower_case_table_names','StringComparison.Ordinal)', 'StringComparison.OrdinalIgnoreCase)', 'Unsupported lower_case_table_names mode'):
            self.assertIn(token,helper)
        self.assertIn('Target already exists:',s)
        self.assertIn('Copied row counts differ',s)
        self.assertIn('Source retained'.lower(),s.lower())
        self.assertIn('EnsureExtensions',s)
    def test_consolidated_entrypoints(self):
        for mode,file in [('Create','Create'),('Drop','Drop'),('Reset','Reset'),('Update','Update'),('Validate','Validate'),('Backup','Backup'),('Plan','Plan')]:
            s=read(S/(file+'-AllDatabases.bat'))
            self.assertIn('Invoke-DatabaseManager.ps1',s)
            self.assertIn('-Mode '+mode+' %*',s)
        # Compatibility launchers may remain: verify their actual dispatch targets.
        for name,target in [('Initialize-Database.bat','Initialize-Database.ps1'),('Initialize-LogDb.bat','Invoke-LocalLogDb.ps1'),('Update-DatabaseSchema.bat','Update-DatabaseSchema.ps1'),('Validate-Database.bat','Validate-Database.ps1')]:
            if (S/name).exists():
                self.assertIn(target,read(S/name))
                self.assertTrue((S/target).is_file(),target)
        for name in ('Get-DatabaseHistory.ps1','Get-DatabaseStatus.ps1','Initialize-Database.ps1','Update-DatabaseSchema.ps1','Validate-Database.ps1'):
            if (S/name).exists():
                self.assertIn('Invoke-DatabaseProvisioning.ps1',read(S/name))
                self.assertTrue((S/'Invoke-DatabaseProvisioning.ps1').is_file())
        s=read(ROOT/'GameTool/App/DatabaseDiagnosticsDialog.cs')
        self.assertIn('Invoke-DatabaseManager.ps1',s)
        self.assertNotIn('--logdb-status-all',s)
if __name__=='__main__':unittest.main(verbosity=2)
