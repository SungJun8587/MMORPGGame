"""Ownership, CLI/plan contracts and read-only integration. No MySQL or C# execution."""
import json, subprocess, sys, tempfile, unittest
from pathlib import Path
import xml.etree.ElementTree as ET
ROOT=Path(__file__).resolve().parents[2]
read=lambda p:(ROOT/p).read_text(encoding='utf-8-sig')
class MigrationOwnership(unittest.TestCase):
    def test_schema_owner(self):
        d=ROOT/'DatabaseMigrator/Schema/Log'
        self.assertEqual(len(list(d.glob('*.sql'))),6)
        self.assertFalse((ROOT/'GameServer/LogServer/Sql').exists())
        project=ET.parse(ROOT/'DatabaseMigrator/DatabaseMigrator.csproj')
        embedded=';'.join(x.attrib['Include'] for x in project.findall('.//EmbeddedResource')).split(';')
        self.assertEqual(len(embedded),5)
        self.assertTrue(all((ROOT/'DatabaseMigrator'/p).is_file() for p in embedded))
        self.assertNotIn('EmbeddedResource',read('GameServer/LogServer/Game.LogServer.csproj'))
        self.assertIn('Compile Remove="LogDbProvisioner.cs;LogDbPartitionMaintenance.cs"',read('GameServer/LogServer/Game.LogServer.csproj'))
    def test_no_runtime_ddl_dispatch(self):
        p=read('GameServer/LogServer/Program.cs')
        self.assertIn('schema operations moved to DatabaseMigrator',p)
        for token in ['LogDbProvisioner.RunAsync','LogDbPartitionMaintenance.RunAsync','NumericLogProjection.PrepareAsync']:
            self.assertNotIn(token,p)
        self.assertNotIn('ALTER TABLE',read('GameServer/LogServer/NumericLogProjection.cs'))
        s=read('GameServer/LogServer/LogDbReadAccess.cs')
        self.assertIn('_READONLY_CONNECTION',s)
        self.assertNotIn('_DBA_CONNECTION',s)
        self.assertIn('SET SESSION TRANSACTION READ ONLY',s)
    def test_endpoint_scope_and_offline(self):
        s=read('DatabaseMigrator/LogDb/LogDbCommands.cs')
        for token in ['--apply','--offline','--server-root','supervisor.lock','Stack.lock','GetProcessesByName','LogDbOperations.LoadLogMapping(root)','Infrastructure.json','Group mapping mismatch','DB role collision','cs.Database!=database','cs.Port!=port','VerifyFull','!Name(writer)','!Name(reader)','string.IsNullOrWhiteSpace(cs.UserID)','(!write && cs.UserID!=reader)','string.Equals(cs.Server,host,StringComparison.OrdinalIgnoreCase)']:
            self.assertIn(token,s)
        self.assertLess(s.index('ValidateTarget(opt,serverRoot'),s.index('CREATE DATABASE IF NOT EXISTS'))
        self.assertIn('LogDbCommands.Recognized(args)',read('DatabaseMigrator/Program.cs'))
    def test_generated_plan_real(self):
        with tempfile.TemporaryDirectory() as tmp:
            base=Path(tmp)
            plan=base/'plan'
            subprocess.run([sys.executable,str(ROOT/'GameTool/Scripts/Server/Configuration/Plan-LogServer.py'),'--config',str(ROOT/'GameServer/Config'),'--audit-root',str(base/'logs'),'--output',str(plan)],check=True,capture_output=True)
            entries=json.loads((plan/'LogServer.Plan.json').read_text(encoding="utf-8-sig"))
            self.assertTrue(entries)
            for e in entries:
                text=(plan/f"LogDB.{e['scope']}.sql.txt").read_text(encoding="utf-8-sig")
                self.assertIn('DatabaseMigrator.dll --provision-logdb',text)
                self.assertIn('DatabaseMigrator.dll --validate-logdb',text)
                self.assertTrue(all(l.startswith('--') for l in text.splitlines()))
    def test_ui_and_cleanup_guards(self):
        u=read('GameTool/App/LogServerOperationsDialog.cs')
        self.assertIn('DatabaseMigrator LogDB 검증',u)
        self.assertIn('"--validate-logdb",dialog.FileName',u)
        self.assertNotIn('"--provision-logdb",dialog.FileName',u)
        # The retired cleanup script is optional after migration; verify source ownership directly.
        for name in ('LogDbProvisioner.cs','LogDbPartitionMaintenance.cs','Sql'):
            self.assertFalse((ROOT/'GameServer/LogServer'/name).exists(),name)
        cleanup=ROOT/'DatabaseMigrator/Remove-LegacyLogDbSources.ps1'
        if not cleanup.exists():
            return
        c=read('DatabaseMigrator/Remove-LegacyLogDbSources.ps1')
        self.assertIn('Get-FileHash',c)
        self.assertIn('SupportsShouldProcess',c)
        self.assertIn('if($Apply -and $PSCmdlet.ShouldProcess',c)
        self.assertLess(c.index('Get-FileHash'),c.index('Remove-Item'))
if __name__=='__main__':unittest.main(verbosity=2)
