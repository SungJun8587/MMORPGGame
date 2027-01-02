"""Executable topology/package tests plus static transaction contract checks."""
import copy
import importlib.util
import json
import runpy
import tempfile
import unittest
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
CONFIG=ROOT/"GameServer/Config"
SCRIPTS=ROOT/"GameTool/Scripts"
plan=runpy.run_path(str(SCRIPTS/"Server/Configuration/Plan-LogServer.py"))
verify=runpy.run_path(str(SCRIPTS/"Client/Deployment/Patch/Verify-ServerPackage.py"))
read=lambda p:p.read_text(encoding="utf-8-sig")

class Tests(unittest.TestCase):
    def test_topology_and_disabled_groups(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp)
            entries=plan["plan"](CONFIG,str(root/"audit"))
            self.assertEqual([e["scope"] for e in entries],["Global","Group01"])
            self.assertEqual([e["scope"] for e in plan["plan"](CONFIG,str(root/"audit"),True)],["Global","Group01","Group02"])
            dest=root/"plan"; plan["write_plan"](entries,dest)
            config=json.loads((dest/"LogServer.Group01.json").read_text(encoding="utf-8"))
            relay=json.loads((dest/"LogRelay.Group01.json").read_text(encoding="utf-8"))
            self.assertEqual(config["GroupId"],relay["GroupId"])
            self.assertNotEqual(config["ExpectedDatabase"],relay["ExpectedDatabase"])
            self.assertNotEqual(config["StopFile"],relay["StopFile"])
            self.assertFalse((dest/"LogRelay.Global.json").exists())
            with self.assertRaises(FileExistsError):plan["write_plan"](entries,dest)
    def test_topology_alias_and_wrong_mapping_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp)
            for name in ("Infrastructure.json","ServerTopology.json","LogServer.json"):
                (root/name).write_text(read(CONFIG/name), encoding="utf-8")
            p=root/"ServerTopology.json"; original=json.loads(read(p))
            ip=root/"Infrastructure.json"; initial=json.loads(read(ip))
            wrong=copy.deepcopy(initial);wrong["MySql"]["LogDB01"]["Database"]="GameDB01"
            ip.write_text(json.dumps(wrong), encoding="utf-8")
            with self.assertRaises(ValueError):plan["plan"](root,str(root/"audit"))
            ip.write_text(json.dumps(initial), encoding="utf-8")
            wrong=copy.deepcopy(original);wrong["Groups"][1]["LogDB"]="LogDB01"
            p.write_text(json.dumps(wrong), encoding="utf-8")
            with self.assertRaises(ValueError):plan["plan"](root,str(root/"audit"))
    def test_legacy_mapping_optional_and_mismatch_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp)
            for name in ("Infrastructure.json", "ServerTopology.json", "LogServer.json"):
                (root/name).write_text(read(CONFIG/name), encoding="utf-8")
            audit=str(root/"audit")
            expected=plan["plan"](root,audit,True)
            top=json.loads(read(root/"ServerTopology.json"))
            legacy={"SchemaVersion":1,"GlobalLogDB":top["Global"]["LogDB"],
                    "Groups":{str(g["GroupId"]):g["LogDB"] for g in top["Groups"]}}
            p=root/"LogServerTopology.json"
            p.write_text(json.dumps(legacy), encoding="utf-8")
            self.assertEqual(expected,plan["plan"](root,audit,True))
            legacy["Groups"].pop("2")
            p.write_text(json.dumps(legacy), encoding="utf-8")
            with self.assertRaises(ValueError):plan["plan"](root,audit,True)
    def test_logserver_binary_package(self):
        with tempfile.TemporaryDirectory() as temp:
            p=Path(temp)
            for ext in (".dll",".deps.json",".exe"):
                (p/("Game.LogServer"+ext)).write_bytes(b"fixture")
            (p/"Game.LogServer.runtimeconfig.json").write_text('{"runtimeOptions":{"tfm":"net8.0"}}', encoding="utf-8")
            verify["verify"](p,"LogServer","win-x64")
            (p/"secret.sql").write_text("test", encoding="utf-8")
            with self.assertRaises(ValueError):verify["verify"](p,"LogServer","win-x64")
    def test_transaction_and_relay_static(self):
        p=read(ROOT/"GameServer/Persistence.MySql/MySqlPlayerStore.cs")
        save=p[p.index("private async Task<IReadOnlyDictionary<ulong, PlayerSaveResult>> SaveBatchCoreAsync"):]
        self.assertLess(save.index("FOR UPDATE"),save.index("_economyAudit.CaptureAsync"))
        self.assertLess(save.index("_economyAudit.CaptureAsync"),save.index("ExecuteBatchAsync(conn, tx"))
        self.assertLess(save.index("PlayerSavePayloadHash.CompareReceipt"),save.index("_economyAudit.CaptureAsync"))
        audit=read(ROOT/"GameServer/Persistence.MySql/EconomySaveAudit.cs")
        self.assertIn("SnapshotReconciliation",audit)
        self.assertIn("AssetFlowType.Correction",audit)
        self.assertIn("INSERT INTO economy_event_outbox",audit)
        relay=read(ROOT/"GameServer/LogServer/OutboxRelay.cs")
        self.assertLess(relay.index("Publish(row,ct)"),relay.index("SET published_utc"))
        self.assertIn("output.Flush(true)",relay)
        self.assertIn("File.Move(temp,target)",relay)
        self.assertIn("VerifyExisting(target,expected)",relay)
        self.assertIn("cursor=0",relay)
        self.assertIn("EventLogFormat.ValidateEnvelope",relay)
        ddl=read(ROOT/"GameServer/Persistence/Operations/EL12_EconomyOutbox.sql")
        self.assertIn("FOREIGN KEY (ledger_id)",ddl)
        self.assertNotIn("DROP TABLE",ddl.upper())

if __name__=="__main__":
    unittest.main(verbosity=2)
