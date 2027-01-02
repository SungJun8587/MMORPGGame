"""Executable supervisor tests. Uses real subprocesses with a fake worker, never MySQL."""
import copy
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parents[2]
PLANNER = ROOT / "GameTool/Scripts/Server/Configuration/Plan-LogServer.py"
STACK = ROOT / "GameTool/Scripts/Server/Process/LogServerStack.py"
planner = runpy.run_path(str(PLANNER))
stack = runpy.run_path(str(STACK))
FAKE = """
import json, os, sys, time
from pathlib import Path
c=json.loads(Path(sys.argv[2]).read_text())
if os.getenv('FAIL_RELAY')=='1' and sys.argv[1]=='--relay':
    sys.exit(17)
p=Path(c['StopFile'])
while not p.exists():
    time.sleep(.03)
"""

class StackTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.plan = self.root / "plan"
        self.state = self.plan / "RunState"
        self.entries = planner["plan"](ROOT / "GameServer/Config", str(self.root / "audit"), True)
        planner["write_plan"](self.entries, self.plan)
        self.binary = self.root / "worker.py"
        self.binary.write_text(FAKE)
        self.env = os.environ.copy()
        for e in self.entries:
            for c in (e["collector"], e["relay"]):
                if c:
                    self.env[c["ConnectionStringEnvironment"]] = "fixture-not-a-real-connection"
        self.children = []

    def tearDown(self):
        for child in self.children:
            if child.poll() is None:
                try:
                    stack["request_stop"](self.state)
                    child.wait(timeout=8)
                except Exception:
                    child.kill()
                    child.wait()
        self.temp.cleanup()

    def start(self, fail=False):
        env = dict(self.env, FAIL_RELAY="1" if fail else "0")
        command = [sys.executable, "-c",
                   "import runpy,sys; m=runpy.run_path(sys.argv[1]); sys.exit(m['run'](sys.argv[2],sys.argv[3],launcher=sys.executable,interval=.05))",
                   str(STACK), str(self.plan), str(self.binary)]
        child = subprocess.Popen(command, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.children.append(child)
        return child

    def wait_until(self, test, timeout=8):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if test():
                return
            time.sleep(.05)
        self.fail("Timed out")

    def test_scope_and_selection(self):
        _, jobs = stack["load_plan"](self.plan)
        self.assertEqual([x[0] for x in jobs], ["LogServer.Global","LogServer.Group01","LogRelay.Group01"])
        with self.assertRaises(ValueError):
            stack["load_plan"](self.plan, {2})
        with self.assertRaises(ValueError):
            stack["load_plan"](self.plan, {99})
        with self.assertRaises(ValueError):
            stack["load_plan"](self.plan, {0, 99})

    def test_tampered_config_and_marker_refused(self):
        path = self.plan / "LogRelay.Group01.json"
        conf = stack["read"](path)
        original = copy.deepcopy(conf)
        conf["ExpectedDatabase"] = "wrong_db"
        stack["write"](path, conf)
        with self.assertRaises(ValueError):
            stack["load_plan"](self.plan)
        stack["write"](path, original)
        document = stack["read"](self.plan / "LogServer.Plan.json")
        document[1]["relay"]["StopFile"] = str(self.root / "other.stop")
        stack["write"](path, document[1]["relay"])
        stack["write"](self.plan / "LogServer.Plan.json", document)
        with self.assertRaises(ValueError):
            stack["load_plan"](self.plan)

    def test_start_duplicate_stop_restart(self):
        child = self.start()
        self.wait_until(lambda: stack["status"](self.state)["state"] == "ProcessesRunning")
        info = stack["status"](self.state)
        self.assertEqual(len(info["children"]), 3)
        duplicate = self.start()
        self.assertNotEqual(duplicate.wait(timeout=5), 0)
        stack["request_stop"](self.state)
        self.assertEqual(child.wait(timeout=8), 0)
        stopped = stack["status"](self.state)
        self.assertEqual(stopped["state"], "Stopped")
        self.assertEqual(stopped["last_run"]["state"], "Stopped")
        self.assertFalse((self.state / "Stack.lock").exists())
        restarted = self.start()
        self.wait_until(lambda: stack["status"](self.state)["state"] == "ProcessesRunning")
        self.assertNotEqual(stack["status"](self.state)["run"], info["run"])
        stack["request_stop"](self.state)
        self.assertEqual(restarted.wait(timeout=8), 0)

    def test_failed_child_stops_siblings(self):
        child = self.start(True)
        self.assertEqual(child.wait(timeout=8), 1)
        info = stack["status"](self.state)["last_run"]
        self.assertEqual(info["state"], "Failed")
        self.assertTrue(all(c["exit_code"] is not None for c in info["children"]))
        self.assertIn(17, [c["exit_code"] for c in info["children"]])

    def test_stale_lock_no_pid_kill_or_auto_cleanup(self):
        token = "a" * 32
        stack["write"](self.state / "Stack.lock", {"run": token, "pid": 1})
        stack["write"](self.state / ("Stack." + token + ".json"), {"run":token,"state":"ProcessesRunning","heartbeat":"2000-01-01T00:00:00+00:00"})
        self.assertEqual(stack["status"](self.state)["state"], "Unknown")
        child = self.start()
        self.assertNotEqual(child.wait(timeout=5), 0)
        self.assertTrue((self.state / "Stack.lock").exists())
        stack["request_stop"](self.state)
        self.assertTrue((self.state / ("Stack." + token + ".stop")).exists())

    def test_provisioning_static_contract(self):
        import re
        source = (ROOT/"DatabaseMigrator/LogDb/LogDbProvisioner.cs").read_text(encoding="utf-8-sig")
        program = (ROOT/"DatabaseMigrator/LogDb/LogDbCommands.Dispatch.cs").read_text(encoding="utf-8-sig")
        project = (ROOT/"DatabaseMigrator/DatabaseMigrator.csproj").read_text(encoding="utf-8-sig")
        self.assertIn('args[2] != "--apply" || args[3] != "--offline"', program)
        self.assertIn("GET_LOCK", source)
        self.assertIn("Unbound nonempty database", source)
        self.assertLess(source.index("!allowed.Contains(table)"), source.index("await ExecuteAsync(db, common[0]"))
        self.assertLess(source.index("VerifyIdentityAsync(db, options, ct)"), source.index("foreach (string sql in common.Skip(1))"))
        self.assertNotIn("UPDATE log_scope", source)
        self.assertIn('EmbeddedResource Include="Schema/Log/001_LogDb.sql;Schema/Log/002_EconomyLogs.sql;', project)
        sqlroot = ROOT/"DatabaseMigrator/Schema/Log"
        for file in ("001_LogDb.sql", "002_EconomyLogs.sql"):
            sql = "\n".join(line for line in (sqlroot/file).read_text().splitlines() if not line.lstrip().startswith("--"))
            table_names = re.findall(r"CREATE TABLE IF NOT EXISTS (\w+)", sql)
            for table in table_names:
                self.assertIn('"'+table+'"',source)
            statements = [stmt.strip() for stmt in sql.split(";") if stmt.strip()]
            self.assertTrue(all(stmt.startswith(("CREATE TABLE IF NOT EXISTS","INSERT INTO log_schema_features","SELECT feature_name")) for stmt in statements))
    def test_read_only_check_contract(self):
        program = (ROOT / "GameServer/LogServer/Program.cs").read_text(encoding="utf-8-sig")
        self.assertIn("VerifyTablesAsync(stop.Token)", program)
        self.assertIn("VerifyAsync(relayStop.Token)", program)
        self.assertLess(program.index("VerifyAsync(relayStop.Token)"), program.index("new OutboxRelay(relayOptions,relayConnection).RunAsync"))
        self.assertLess(program.index("VerifyTablesAsync(stop.Token)"), program.index("collector.ScanAsync"))
        self.assertIn("LIMIT 0", (ROOT/"GameServer/LogServer/OutboxRelay.cs").read_text(encoding="utf-8-sig"))

if __name__ == "__main__":
    unittest.main(verbosity=2)
