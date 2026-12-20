"""Synthetic tests for the report gate; never executes the game or database."""
import importlib.util
from pathlib import Path
import tempfile
import unittest
import json
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location("gs04f", Path(__file__).with_name("Run-GS04F.py"))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


class GateTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

    def trx(self, drop=False, bad=False, skip=False):
        names = []
        for cls, count in gate.CLASSES.items():
            methods = gate.F_METHODS if cls == "RecoveryFaultTests" else ["Case" + str(i) for i in range(count)]
            names.extend("Game.Server.Tests." + cls + "." + m for m in methods)
        if drop:
            names[-1] = "Game.Server.Tests.Other.Case"
        node = ET.Element("TestRun")
        summary = ET.SubElement(node, "ResultSummary")
        ET.SubElement(summary, "Counters", total=str(len(names)), executed=str(len(names)),
                      passed=str(len(names)), failed="0", notExecuted="1" if skip else "0")
        results = ET.SubElement(node, "Results")
        for i, name in enumerate(names):
            ET.SubElement(results, "UnitTestResult", testName=name,
                          outcome="Failed" if bad and i == 0 else "Passed")
        path = self.root / "sample.trx"
        ET.ElementTree(node).write(path)
        return path

    def test_complete_trx(self):
        self.assertEqual(gate.validate_trx(self.trx())["classes"], gate.CLASSES)

    def test_missing_case(self):
        with self.assertRaises(ValueError):
            gate.validate_trx(self.trx(drop=True))

    def test_failure_rejected(self):
        with self.assertRaises(ValueError):
            gate.validate_trx(self.trx(bad=True))

    def test_skipped_rejected(self):
        with self.assertRaises(ValueError):
            gate.validate_trx(self.trx(skip=True))

    def test_manifest_overlay_and_tamper(self):
        docs = self.root / "Docs"
        docs.mkdir()
        file = self.root / "source.cs"
        for stage in "BCDEF":
            file.write_text(stage)
            (docs / ("GS04" + stage + "_Manifest.json")).write_text(json.dumps({
                "format": "GS04" + stage + "-1",
                "files": [{"path": "source.cs", "sha256": gate.sha(file)}]
            }))
        self.assertEqual(gate.check_manifest(self.root), 1)
        file.write_text("changed")
        with self.assertRaises(ValueError):
            gate.check_manifest(self.root)

    def test_fingerprint_detects_change_but_ignores_outputs(self):
        (self.root / "GameServer").mkdir()
        (self.root / "Library" / "Core").mkdir(parents=True)
        (self.root / "SharedPackages.props").write_text("source")
        source = self.root / "GameServer" / "BattleZone.cs"
        source.write_text("old")
        first = gate.fingerprint(self.root)
        (self.root / "GameServer" / "obj").mkdir()
        (self.root / "GameServer" / "obj" / "Generated.cs").write_text("output")
        self.assertEqual(first, gate.fingerprint(self.root))
        source.write_text("new")
        self.assertNotEqual(first, gate.fingerprint(self.root))


if __name__ == "__main__":
    unittest.main()
