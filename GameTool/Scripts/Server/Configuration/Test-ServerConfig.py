import unittest, tempfile, json
from pathlib import Path
from server_config_bundle import initialize, verify, build
class Tests(unittest.TestCase):
    def test_bundle(self):
        with tempfile.TemporaryDirectory() as d:
            root=Path(d); s=root/'secrets.json'; out=root/'bundle'
            s.write_text(json.dumps(dict(accountDb='test-db-a',gatewayDb='test-db-g',accountSecret='a'*32,gatewayKey='b'*32,zoneSecret='c'*32)))
            initialize(out,s,'a'*64); verify(out)
            with self.assertRaises(ValueError): initialize(out,s,'a'*64)
            p=out/'ZoneServer/Config/zoneserver_config.json'; z=json.loads(p.read_text()); z['AuthSecret']='d'*32; p.write_text(json.dumps(z))
            with self.assertRaises(ValueError): verify(out)
    def test_bad(self):
        s=dict(accountDb='db',gatewayDb='db',accountSecret='a'*32,gatewayKey='a'*32,zoneSecret='c'*32)
        with self.assertRaises(ValueError): build(s,'a'*64)
        s['gatewayKey']='b'*32
        with self.assertRaises(ValueError): build(s,'invalid')
if __name__=='__main__': unittest.main()
