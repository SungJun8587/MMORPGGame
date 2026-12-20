"""Unit checks for GS04G runner without database, Redis, or .NET."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('gs04g', Path(__file__).with_name('Run-GS04G.py'))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

class TestGate(unittest.TestCase):
    def test_valid_db(self):
        self.assertEqual(module.check_db('Server=localhost;Database=gs01da_test_a;User ID=x', 'gs01da_test_a'), 'gs01da_test_a')
    def test_production_refused(self):
        with self.assertRaises(ValueError): module.check_db('Database=game_prod;', 'game_prod')
    def test_other_test_db_refused(self):
        with self.assertRaises(ValueError): module.check_db('Database=game_test;', 'game_test')
    def test_mismatch_refused(self):
        with self.assertRaises(ValueError): module.check_db('Database=gs01da_test_one;', 'gs01da_test_two')
    def test_no_database_refused(self):
        with self.assertRaises(ValueError): module.check_db('Server=localhost;', '')
    def test_report_roundtrip(self):
        with tempfile.TemporaryDirectory() as tmp:
            out=Path(tmp)
            module.write_report(out, {'status':'ok'})
            self.assertEqual((out/'run-status.json').read_text(encoding='utf-8'), '{\n  "status": "ok"\n}')
            self.assertFalse((out/'run-status.tmp').exists())

if __name__ == '__main__': unittest.main()
