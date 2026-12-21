# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)
import json, tempfile, unittest, subprocess, argparse
from pathlib import Path
import server_deployment as S
import manage_asset_manifest as A
import create_patch_release as P

class Tests(unittest.TestCase):
    def test_deployment(self):
        with tempfile.TemporaryDirectory() as t:
            r=Path(t); assets=r/'assets'; assets.mkdir(); (assets/'sample.bin').write_bytes(b'asset')
            A.write(assets/A.NAME,A.inventory(assets))
            key=r/'private.pem'; pub=r/'public.pem'
            subprocess.run(['openssl','genpkey','-algorithm','RSA','-pkeyopt','rsa_keygen_bits:2048','-out',str(key)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            subprocess.run(['openssl','pkey','-in',str(key),'-pubout','-out',str(pub)],check=True,stdout=subprocess.DEVNULL)
            store=r/'store'; rid=P.build(SOURCE,assets,store,key,1)
            secrets=r/'secrets.json'; secrets.write_text(json.dumps(dict(accountDb='test-a',gatewayDb='test-g',accountSecret='a'*32,gatewayKey='b'*32,zoneSecret='c'*32)))
            data=r/'data'; S.B.initialize(SOURCE,data,secrets,rid)
            binary=r/'binary'
            for role in S.ROLES:
                d=binary/role; d.mkdir(parents=True); base='Game.'+role
                for suffix in ('.dll','.deps.json','.exe'): (d/(base+suffix)).write_bytes(b'fixture')
                (d/(base+'.runtimeconfig.json')).write_text('{"runtimeOptions":{"tfm":"net8.0"}}')
            out=r/'out'; S.assemble(binary,data,store,out,pub,'win-x64'); S.verify(out,pub)
            with self.assertRaises(ValueError): S.assemble(binary,data,store,out,pub,'win-x64')
            f=out/'GatewayServer/Game.GatewayServer.dll'; f.write_bytes(b'changed')
            with self.assertRaises(ValueError): S.verify(out,pub)
            f.write_bytes(b'fixture'); S.verify(out,pub)
            blob=next((store/'blobs').iterdir()); blob.write_bytes(b'corrupt')
            with self.assertRaises(ValueError): S.assemble(binary,data,store,r/'bad',pub,'win-x64')
            self.assertFalse((r/'bad').exists())
if __name__=='__main__':
    p=argparse.ArgumentParser(); p.add_argument('--source',required=True,type=Path); SOURCE=p.parse_args().source.absolute(); unittest.main(argv=['test'])
