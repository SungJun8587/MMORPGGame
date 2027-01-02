"""Static regression for directory-based offline guard; no DB access."""
import unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]/"DatabaseMigrator/LogDb"
def read(name): return (ROOT/name).read_text(encoding="utf-8-sig")
class Guard(unittest.TestCase):
    def test_direct_cli_preserves_config_parent(self):
        self.assertIn("AcquireOfflineDirectory(root,opt,Path.GetDirectoryName(Path.GetFullPath(config))!)",read("LogDbCommands.cs"))
    def test_managed_calls_use_directory(self):
        for name in ("AllDatabases.cs","LocalLogDb.cs","LogDbOperations.cs"):
            s=read(name)
            self.assertIn("LogDbCommands.AcquireOfflineDirectory(",s)
            self.assertNotIn("LogServer.Global.json",s)
            self.assertIn("Stack.lock",s)
    def test_guard_preserved(self):
        s=read("LogDbCommands.cs")
        for token in ("supervisor.lock","FileShare.None","active.json","RunState","Stack.lock","opt.StopFile","GetProcessesByName","handle.Dispose()"):
            self.assertIn(token,s)
if __name__=="__main__": unittest.main(verbosity=2)
