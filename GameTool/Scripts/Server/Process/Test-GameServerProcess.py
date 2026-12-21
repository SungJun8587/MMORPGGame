# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)
import importlib.util, os, pathlib, signal, sys, tempfile, threading, time, unittest
from unittest.mock import patch
import game_server_supervisor as m

@unittest.skipIf(os.name=='nt','POSIX fixture')
class Tests(unittest.TestCase):
    def test_run_stop_and_stale(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=pathlib.Path(tmp); role='ZoneServer'; (root/role).mkdir()
            exe=root/role/'Game.ZoneServer'
            exe.write_text('#!'+sys.executable+'\nimport signal,time,sys\nfrom pathlib import Path\nsignal.signal(signal.SIGTERM,lambda *a:sys.exit(0))\nPath("ready").touch()\nwhile True: time.sleep(.1)\n'); exe.chmod(0o700)
            def request():
                state=root/'.server-process'; deadline=time.monotonic()+10
                while time.monotonic()<deadline:
                    if (root/role/'ready').exists() and list(state.glob('*.ZoneServer.json')):
                        token=m.read(state/'active.json')['token']; m.write_new(state/(token+'.stop'),{}); return
                    time.sleep(.05)
            t=threading.Thread(target=request,daemon=True); t.start()
            with patch.object(m,'verify'):
                self.assertEqual(m.supervise(root,(role,)),0)
                t.join(2); self.assertFalse((root/'.server-process/active.json').exists())
                results=list((root/'.server-process').glob('*.result.json'))
                self.assertEqual(len(results),1)
                result=m.read(results[0]); self.assertTrue(result['processShutdownClean'])
                self.assertFalse(result['restartAuthorized'])
                self.assertEqual(result['exitCodes'],{role:0})
                m.write_new(root/'.server-process/active.json',{})
                with self.assertRaises(ValueError): m.supervise(root,(role,))
    def test_gateway_failure_preserves_dependencies(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=pathlib.Path(tmp)
            children=[]
            class Child:
                def __init__(self, role):
                    self.role=role; self.pid=100+len(children); self.returncode=None
                    children.append(self)
                def poll(self): return self.returncode
                def send_signal(self, sig):
                    self.returncode=1 if self.role=='GatewayServer' else 0
                def wait(self, timeout): return self.returncode
            roles=('AccountServer','GatewayServer','ZoneServer')
            for role in roles: (root/role).mkdir()
            def spawn(args, **kwargs):
                c=Child(kwargs['cwd'].name)
                if c.role=='ZoneServer':
                    state=root/'.server-process'; token=m.read(state/'active.json')['token']
                    m.write_new(state/(token+'.stop'),{})
                return c
            with patch.object(m,'verify'), patch.object(m,'check_ports'), patch.object(m,'command',return_value=['fixture']), patch.object(m.subprocess,'Popen',side_effect=spawn), patch.object(m.socket,'create_connection'):
                self.assertEqual(m.supervise(root,roles),2)
            self.assertTrue((root/'.server-process/active.json').exists())
            self.assertIsNone(children[0].returncode)
            self.assertIsNone(children[2].returncode)
            result=m.read(next((root/'.server-process').glob('*.result.json')))
            self.assertFalse(result['processShutdownClean'])
            self.assertFalse(result['restartAuthorized'])
            self.assertEqual(result['exitCodes']['GatewayServer'],1)
            self.assertIsNone(result['exitCodes']['ZoneServer'])

    def test_exclusive_lock(self):
        with tempfile.TemporaryDirectory() as tmp:
            p=pathlib.Path(tmp)/'lock'
            with m.lock(p):
                with self.assertRaises(OSError):
                    with m.lock(p): pass

if __name__=='__main__': unittest.main()
