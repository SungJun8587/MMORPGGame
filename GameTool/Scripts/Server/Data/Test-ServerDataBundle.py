# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)
import argparse, tempfile, unittest, json
from pathlib import Path
from server_data_bundle import initialize, verify

class Tests(unittest.TestCase):
    def test_snapshot(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp); secrets=root/'secrets.json'; out=root/'bundle'
            secrets.write_text(json.dumps(dict(accountDb='test-a',gatewayDb='test-g',accountSecret='a'*32,gatewayKey='b'*32,zoneSecret='c'*32)))
            result=initialize(SOURCE,out,secrets,'a'*64)
            print(json.dumps(result)); self.assertEqual(result,verify(out))
            with self.assertRaises(ValueError): initialize(SOURCE,out,secrets,'a'*64)
            p=out/'ZoneServer/GameData/Hero.json'; original=p.read_bytes(); p.write_bytes(original+b' ')
            with self.assertRaises(ValueError): verify(out)
            p.write_bytes(original)
            f=out/'GatewayServer/GatewayServer.Features.json'; cfg=json.loads(f.read_text()); cfg['Data']['ExpectedClientVersion']='0'*64; f.write_text(json.dumps(cfg))
            with self.assertRaises(ValueError): verify(out)
if __name__=='__main__':
    p=argparse.ArgumentParser(); p.add_argument('--source',required=True,type=Path); SOURCE=p.parse_args().source
    unittest.main(argv=['test'])
