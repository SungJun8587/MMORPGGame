import tempfile
import unittest
from pathlib import Path
from GameDataManifest import write_manifest, verify


class ManifestTests(unittest.TestCase):
    def test_inventory(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            hero = root / 'Hero.json'
            hero.write_bytes(b'{}')
            first = write_manifest(root, 'client')
            self.assertEqual(first, write_manifest(root, 'client'))
            self.assertEqual(first, verify(root, 'client'))
            with self.assertRaises(ValueError):
                verify(root, 'server')
            hero.write_bytes(b'[]')
            with self.assertRaises(ValueError):
                verify(root, 'client')
            hero.write_bytes(b'{}')
            extra = root / 'Extra.json'
            extra.write_bytes(b'{}')
            with self.assertRaises(ValueError):
                verify(root, 'client')
            extra.unlink()
            (root / 'secret.xlsx').write_bytes(b'secret')
            with self.assertRaises(ValueError):
                verify(root, 'client')
            server = write_manifest(root, 'server')
            self.assertEqual(len(server['files']), 1)
            self.assertNotEqual(first['dataVersion'], server['dataVersion'])
            hero.unlink()
            with self.assertRaises(ValueError):
                verify(root, 'server')


if __name__ == '__main__':
    unittest.main()
