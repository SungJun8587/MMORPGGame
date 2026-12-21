#!/usr/bin/env python3
"""Fixtures for the root profile cleanup; no repository edits."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

path = Path(__file__).resolve().parents[2] / "Migration/Cleanup/Complete-GameViewerConfigMove.py"
spec = importlib.util.spec_from_file_location("configmove", path)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

class MoveTests(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.root = Path(d.name)
        self.viewer = self.root / "GameViewer"
        (self.viewer / "App").mkdir(parents=True)
        (self.viewer / "Config").mkdir()
        gt = self.root / "GameTool"
        gt.mkdir()
        (gt / "GameTool.csproj").write_text("<Project/>")
        self.project = self.viewer / "App/GameViewer.App.csproj"
        self.project.write_text("<Project>" + "".join(f'<None Include="..\\Config\\{name}" Link="Config\\{name}" />' for name in mod.PROFILES) + "</Project>")
        for name in mod.PROFILES:
            for folder in (self.viewer, self.viewer / "Config"):
                (folder / name).write_bytes(b'{"Auto":true}')
        self.engine = self.viewer / "Config/EngineSettings.json"
        self.engine.write_bytes(b'{"Version":1}')

    def test_preview(self):
        mod.run(self.root, False)
        self.assertTrue(all((self.viewer / n).exists() for n in mod.PROFILES))

    def test_remove_and_repeat(self):
        mod.run(self.root, True)
        self.assertTrue(all(not (self.viewer / n).exists() for n in mod.PROFILES))
        self.assertTrue(all((self.viewer / "Config" / n).read_bytes() == b'{"Auto":true}' for n in mod.PROFILES))
        self.assertEqual(self.engine.read_bytes(), b'{"Version":1}')
        mod.run(self.root, True)

    def test_changed_second_file_blocks_both(self):
        (self.viewer / mod.PROFILES[1]).write_bytes(b'{"Auto":false}')
        with self.assertRaises(ValueError):
            mod.run(self.root, True)
        self.assertTrue(all((self.viewer / n).exists() for n in mod.PROFILES))

    def test_missing_destination(self):
        (self.viewer / "Config" / mod.PROFILES[1]).unlink()
        with self.assertRaises(ValueError):
            mod.run(self.root, True)
        self.assertTrue(all((self.viewer / n).exists() for n in mod.PROFILES))

    def test_old_project(self):
        self.project.write_text("<Project/>")
        with self.assertRaises(ValueError):
            mod.run(self.root, True)

    def test_link(self):
        target = self.viewer / "Config" / mod.PROFILES[1]
        target.unlink()
        try:
            target.symlink_to(self.viewer / mod.PROFILES[1])
        except OSError:
            self.skipTest("symlinks unavailable")
        with self.assertRaises(ValueError):
            mod.run(self.root, True)

if __name__ == "__main__":
    unittest.main(verbosity=2)
