#!/usr/bin/env python3
"""Regression checks for GameTool script audit with and without legacy Tools."""
import importlib.util
import pathlib
import tempfile
import unittest

MODULE = pathlib.Path(__file__).with_name('Audit-GameToolScripts.py')
spec = importlib.util.spec_from_file_location('gametool_script_audit', MODULE)
audit = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)

class ScriptAuditTests(unittest.TestCase):
    def test_without_legacy_tools(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            scripts = root / 'GameTool' / 'Scripts' / 'Tool' / 'Diagnostics'
            scripts.mkdir(parents=True)
            (scripts / 'Example.py').write_text('print(1)\n', encoding='utf-8')
            report = audit.scan(root)
            self.assertFalse(report['summary']['legacy_tools_present'])
            self.assertEqual(report['summary']['legacy_scripts'], 0)
            self.assertEqual(report['summary']['gametool_scripts'], 1)
            self.assertEqual(report['gametool_inventory'], ['GameTool/Scripts/Tool/Diagnostics/Example.py'])

    def test_with_legacy_tools(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            scripts = root / 'GameTool' / 'Scripts' / 'Tool' / 'Diagnostics'
            scripts.mkdir(parents=True)
            (scripts / 'Example.py').write_text('print(1)\n', encoding='utf-8')
            legacy = root / 'Tools'
            legacy.mkdir()
            (legacy / 'Example.py').write_text('print(1)\n', encoding='utf-8')
            report = audit.scan(root)
            self.assertTrue(report['summary']['legacy_tools_present'])
            self.assertEqual(report['summary']['byte_identical'], 1)
            self.assertEqual(report['scripts'][0]['classification'], 'byte_identical')

    def test_missing_scripts_is_error(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaisesRegex(ValueError, 'GameTool/Scripts'):
                audit.scan(pathlib.Path(temp))

if __name__ == '__main__':
    unittest.main()
