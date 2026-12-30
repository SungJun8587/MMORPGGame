"""Offline regression for exact plan checksums and managed readiness predicate."""
import hashlib,json,re,sqlite3,unittest,pathlib,sys
HERE=pathlib.Path(__file__).resolve()
ROOT=HERE.parents[2]
class ProvisioningTests(unittest.TestCase):
    def test_manifest(self):
        root=pathlib.Path(sys.argv[1]) if len(sys.argv)>1 else ROOT/"GameServer/Persistence"
        manifest=json.loads((ROOT/"GameServer/Persistence/Provisioning/DatabaseMigrationPlan.json").read_text())
        for role,count in (("account",1),("game",45)):
            scripts=manifest[role]["scripts"]
            self.assertEqual([s["version"] for s in scripts],list(range(1,count+1)))
            for s in scripts:
                p=root/s.get("directory",manifest[role]["directory"])/s["file"]
                text=p.read_text(encoding="utf-8-sig").replace("\r\n","\n")
                self.assertEqual(hashlib.sha256(text.encode()).hexdigest(),s["sha256"])
    def test_managed_cleanup(self):
        manifest=json.loads((ROOT/"GameServer/Persistence/Provisioning/DatabaseMigrationPlan.json").read_text())
        migration=manifest["game"]["scripts"][-1]
        self.assertEqual(migration["version"],45)
        self.assertEqual(migration["directory"],"ManagedGameSchema")
        root=pathlib.Path(sys.argv[1]) if len(sys.argv)>1 else ROOT/"GameServer/Persistence"
        sql=(root/migration["directory"]/migration["file"]).read_text(encoding="utf-8-sig")
        ddl=re.sub(r"--[^\n]*","",sql).strip()
        self.assertEqual(ddl,"DROP TABLE accounts, game_tickets, game_ticket_gate;")
        fence=(ROOT/"GameServer/Persistence.MySql/MySqlProvisioningFence.cs").read_text(encoding="utf-8-sig")
        pairs=re.findall(r'\("([^"]+)","([0-9a-f]{64})"\)',fence)
        self.assertEqual(pairs,[(s["file"].split("_",1)[1][:-4],s["sha256"]) for role in ("account","game") for s in manifest[role]["scripts"]])
    def test_marker_predicate(self):
        text=(ROOT/"GameServer/Persistence.MySql/MySqlProvisioningFence.cs").read_text(encoding="utf-8-sig")
        sql=re.search(r'cmd.CommandText=@"(SELECT COUNT\(\*\) FROM cfg_db_provision_state p.*?)";',text,re.S).group(1)
        db=sqlite3.connect(":memory:")
        db.executescript("CREATE TABLE cfg_db_provision_state(id,db_role,ready,pending_version,target_version); CREATE TABLE schema_version(version); INSERT INTO cfg_db_provision_state VALUES(1,'game',1,NULL,2); INSERT INTO schema_version VALUES(1),(2);")
        self.assertEqual(db.execute(sql,{"role":"game"}).fetchone()[0],1)
        for mutation in ["UPDATE cfg_db_provision_state SET ready=0","UPDATE cfg_db_provision_state SET pending_version=2","UPDATE cfg_db_provision_state SET db_role='account'","DELETE FROM schema_version WHERE version=2","UPDATE schema_version SET version=3 WHERE version=2","UPDATE cfg_db_provision_state SET target_version=0"]:
            with self.subTest(mutation=mutation):
                db.execute("SAVEPOINT t");db.execute(mutation)
                self.assertEqual(db.execute(sql,{"role":"game"}).fetchone()[0],0)
                db.execute("ROLLBACK TO t");db.execute("RELEASE t")
        db.close()
if __name__=="__main__":
    unittest.main(argv=[sys.argv[0]],verbosity=2)
