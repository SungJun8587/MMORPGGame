"""Local LogDB contract and fixture checks, no live DB, SDK or PowerShell required."""
import json, re, unittest
from pathlib import Path
from xml.etree import ElementTree
ROOT=Path(__file__).resolve().parents[2]
def read(path): return (ROOT/path).read_text(encoding='utf-8-sig')
def config(name): return json.loads(read('GameServer/Config/'+name+'.json'))
boot=read('DatabaseMigrator/LogDb/LocalLogDb.cs')
script='GameTool/Scripts/Server/Database/'
ps=read(script+'Invoke-DatabaseManager.ps1')
log=config('LogServerTopology')
stores=config('Infrastructure')['MySql']
logrefs={log['GlobalLogDB'],*log['Groups'].values()}
class LocalLogDb(unittest.TestCase):
    def test_topology(self):
        groups=config('ServerTopology')['Groups']
        active=[log['GlobalLogDB']]+[log['Groups'][str(g['GroupId'])] for g in groups]
        self.assertEqual([stores[key]['Database'] for key in active],['GlobalLogDB','LogDB01','LogDB02'])
        protected={d['Database'].lower() for k,d in stores.items() if k not in logrefs}
        self.assertTrue(protected.isdisjoint({v['Database'].lower() for k,v in stores.items() if k in logrefs}))
        self.assertNotIn('GetProperty("Enabled").GetBoolean()',boot)
        self.assertIn('protectedSchemas.Contains(t.Database)',boot)
    def test_templates(self):
        for scope,idx in [('Global',0),('Group01',1),('Group02',2)]:
            c=config('LogServer.'+scope)
            self.assertEqual(c['GroupId'],idx)
            self.assertEqual(c['ExpectedDatabase'],stores[log['GlobalLogDB'] if idx==0 else log['Groups'][str(idx)]]['Database'])
            self.assertEqual(c['ConnectionStringEnvironment'],'MMORPG_LOGDB_'+scope.upper()+'_CONNECTION')
    def test_guards(self):
        for token in ['AcquireOffline','Stack.lock','InspectLocal(t,args','ApplyLocal(item,root']:
            self.assertIn(token,boot)
        self.assertLess(boot.index('await InspectLocal(t,args'),boot.index('await ApplyLocal(item,root'))
        self.assertNotRegex(boot,r'(?i)\b(?:DROP|TRUNCATE|DELETE|REVOKE)\s')
        self.assertIn('if (!plan.Numeric)',boot)
        self.assertIn('!numeric.All(tables.Contains)',boot)
        self.assertIn('await Scope(db,t,ct)',boot)
    def test_host_and_grants(self):
        for token in ["SUBSTRING_INDEX(USER(),'@',-1)",'hosts.Count==0 && !update','CURRENT_USER()',
                      'GrantPolicy(rules','foreach (string role in plan.NewRoles)','await CheckUsers','partial_revokes']:
            self.assertIn(token,boot)
        self.assertNotIn('ALTER USER',boot)
    def test_coverage(self):
        policy=read('GameServer/LogServer/LogDbPartitionPlan.cs')
        routes=re.findall(r'new\("(\w+_logs)","\w+",(true|false)\)',policy)
        self.assertEqual(len(routes),10)
        self.assertEqual([k for k,v in routes if v=='true'],['gold_logs'])
        self.assertIn('CoverageAsync(t.Options,14,3,true',boot)
        self.assertIn('NumericLogMigration.VerifyAsync',boot)
    def test_embedded_tables(self):
        proj=ElementTree.parse(ROOT/'DatabaseMigrator/DatabaseMigrator.csproj')
        paths=proj.find('.//EmbeddedResource').attrib['Include'].split(';')
        tables=[set(re.findall(r'CREATE TABLE (?:IF NOT EXISTS )?(\w+)',read('DatabaseMigrator/'+p))) for p in paths]
        self.assertEqual([len(t) for t in tables],[3,11,1,2,10])
        self.assertEqual(len(set.union(*tables)),27)
        self.assertEqual(len(tables[0]|tables[3]),5)
        self.assertEqual({t+'_numeric' for t in tables[1] if t.endswith('_logs')},tables[4])
    def test_wrappers(self):
        for name,mode in [('Create-AllDatabases','Create'),('Update-AllDatabases','Update'),('Validate-AllDatabases','Validate'),('Set-DatabasePasswords','Session')]:
            bat=read(script+name+'.bat')
            self.assertIn('Invoke-DatabaseManager.ps1',bat)
            self.assertIn('-Mode '+mode+' %*',bat)
            self.assertIn('exit /b %ERRORLEVEL%',bat)
        self.assertIn('$Apply -xor $Offline',ps)
    def test_secrets(self):
        self.assertIn('-AsSecureString',ps)
        self.assertIn('DbConnectionStringBuilder',ps)
        self.assertIn('$pending.Clear()',ps)
        self.assertNotRegex(ps,r'(?i)Set-Content|Out-File|setx\b')
        self.assertNotIn('$secret',ps.split("if($Scope -eq 'Data')")[1])
if __name__=='__main__':unittest.main(verbosity=2)
