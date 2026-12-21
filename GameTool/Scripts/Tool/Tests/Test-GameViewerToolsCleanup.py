#!/usr/bin/env python3
"""Portable tests for cleanup guards using a temporary synthetic repository."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

SCRIPT = Path(__file__).resolve().parents[2]/"Migration/Cleanup/Remove-GameViewerTools.py"
spec = importlib.util.spec_from_file_location("cleanup",SCRIPT)
cleanup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cleanup)
class CleanupTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base=Path(self.temp.name)
        self.root=self.base/"repo"
        self.tools=self.root/cleanup.FOLDER
        self.tools.mkdir(parents=True)
        self.backup=self.base/"backup"
        self.put("GameViewer/GameViewer.sln","Microsoft Visual Studio Solution File")
        self.put("GameTool/GameTool.csproj","<Project/>")
        self.put("GameViewer/Tools/old.py","original")
        for rel in cleanup.MIGRATED: self.put("GameTool/Scripts/"+rel,"# test stub")
        self.manifest=self.base/"manifest.json"
        self.manifest.write_text(json.dumps({"files":[{"path":"old.py","sha256":hashlib.sha256(b"original").hexdigest()}]}))
        saved=cleanup.MANIFEST
        cleanup.MANIFEST=self.manifest
        self.addCleanup(setattr,cleanup,"MANIFEST",saved)
    def put(self,name,body):
        p=self.root/name;p.parent.mkdir(parents=True,exist_ok=True);p.write_text(body,encoding="utf-8")
    def check(self,apply=False,backup=None):
        cleanup.run(self.root,apply,backup)
    def test_preview(self):
        self.check()
        self.assertTrue(self.tools.exists())
        self.assertFalse(self.backup.exists())
    def test_apply_and_repeat(self):
        self.put("GameViewer/Tools/obj/file.cache","build")
        self.put("GameViewer/Assets/keep.png","keep")
        self.put("Tools/unrelated.py","keep")
        self.check(True,self.backup)
        self.assertFalse(self.tools.exists())
        self.assertTrue((self.root/"GameViewer/Assets/keep.png").exists())
        self.assertTrue((self.root/"Tools/unrelated.py").exists())
        with zipfile.ZipFile(next(self.backup.glob("*.zip"))) as z:
            self.assertEqual(z.read("GameViewer/Tools/old.py"),b"original")
            self.assertEqual(z.read("GameViewer/Tools/obj/file.cache"),b"build")
            self.assertIsNone(z.testzip())
        self.check(True,self.backup)
        self.assertEqual(len(list(self.backup.glob("*.zip"))),1)
    def test_changed(self):
        self.put("GameViewer/Tools/old.py","changed")
        with self.assertRaises(ValueError): self.check(True,self.backup)
        self.assertTrue(self.tools.exists())
    def test_unknown(self):
        self.put("GameViewer/Tools/new.py","unknown")
        with self.assertRaises(ValueError): self.check(True,self.backup)
    def test_solution_reference(self):
        self.put("GameViewer/GameViewer.sln",'Project("id") = "RenderSnapshot", "Tools\\RenderSnapshot.csproj"')
        with self.assertRaises(ValueError): self.check(True,self.backup)
    def test_external_reference(self):
        self.put("GameServer/build.ps1",'python GameViewer/Tools/old.py')
        with self.assertRaises(ValueError): self.check(True,self.backup)
    def test_missing_migration(self):
        (self.root/"GameTool/Scripts"/cleanup.MIGRATED[0]).unlink()
        with self.assertRaises(ValueError): self.check(True,self.backup)
    def test_backup_inside_repository(self):
        with self.assertRaises(ValueError): self.check(True,self.root/"backup")
    def test_link(self):
        other=self.base/"outside"
        other.write_text("keep")
        try: (self.tools/"link").symlink_to(other)
        except OSError: self.skipTest("symlinks unavailable")
        with self.assertRaises(ValueError): self.check(True,self.backup)
        self.assertEqual(other.read_text(),"keep")
if __name__=="__main__": unittest.main(verbosity=2)
