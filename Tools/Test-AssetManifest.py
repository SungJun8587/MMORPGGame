import tempfile
from pathlib import Path
import unittest
import AssetManifest as a

class Tests(unittest.TestCase):
    def test_inventory_diff(self):
        with tempfile.TemporaryDirectory() as t:
            r=Path(t); (r/'a.png').write_bytes(b'a'); (r/'b.json').write_bytes(b'b')
            old=a.inventory(r); a.write(r/a.NAME,old)
            self.assertEqual(a.verify(r),old)
            (r/'a.png').write_bytes(b'c'); (r/'b.json').unlink(); (r/'c.gltf').write_bytes(b'123')
            with self.assertRaises(ValueError): a.verify(r)
            new=a.inventory(r); d=a.diff(old,new)
            self.assertEqual([x['path'] for x in d['changed']],['a.png'])
            self.assertEqual([x['path'] for x in d['added']],['c.gltf'])
            self.assertEqual(d['removed'],['b.json']); self.assertEqual(d['downloadBytes'],4)
            a.write(r/a.NAME,new); self.assertEqual(a.verify(r),new)
    def test_invalid(self):
        for p in ('../a','/a','a\\b','CON.txt','a.','a//b'):
            with self.assertRaises(ValueError): a.safe_path(p)
        with tempfile.TemporaryDirectory() as t:
            r=Path(t); (r/'a').write_bytes(b'x'); (r/'link').symlink_to(r/'a')
            with self.assertRaises(ValueError): a.inventory(r)
    def test_manifest_tamper(self):
        with tempfile.TemporaryDirectory() as t:
            r=Path(t); (r/'a').write_bytes(b'x'); m=a.inventory(r); m['files'][0]['size']=2; a.write(r/a.NAME,m)
            with self.assertRaises(ValueError): a.load(r/a.NAME)

if __name__=='__main__': unittest.main()
