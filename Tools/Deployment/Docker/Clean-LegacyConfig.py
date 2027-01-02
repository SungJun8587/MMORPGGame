"""Preview or back up redundant source JSON. Stop all local/remote writers before apply."""
import argparse
import importlib.util
import json
import shutil
import tempfile
from pathlib import Path

NAMES = ('LogServerTopology.json', 'LogServer.Global.json', 'LogServer.Group01.json', 'LogServer.Group02.json')

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--apply', action='store_true')
    p.add_argument('--offline', action='store_true')
    a = p.parse_args()
    server = Path(__file__).resolve().parents[3] / "GameServer"
    config = server / 'Config'
    scripts = server.parent / 'GameTool/Scripts/Server/Configuration'
    spec = importlib.util.spec_from_file_location('planner', scripts / 'Plan-LogServer.py')
    planner = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(planner)
    entries = planner.plan(config, server / 'AuditLogs', True)
    expected = {'LogServer.' + e['scope'] + '.json': e['collector'] for e in entries}
    paths = [config / n for n in NAMES if (config / n).exists()]
    for path in paths:
        if path.is_symlink(): raise ValueError('Symlink refused: ' + path.name)
        if path.name in expected:
            old = planner.load(path)
            new = dict(expected[path.name])
            if (server / old.get('Directory', '')).resolve() != Path(new['Directory']).resolve():
                raise ValueError('Audit directory mismatch: ' + path.name)
            old['Directory'] = new['Directory']
            if old != new: raise ValueError('Custom collector settings: ' + path.name)
        print('[REDUNDANT]', path.name)
    if not a.apply:
        print('[PREVIEW] No changes. Review all external callers before --apply --offline.')
        return
    if not a.offline: p.error('--apply requires --offline (operator confirmation)')
    if not paths: return
    if (server / 'Runtime/TopologyStack/active.json').exists(): raise ValueError('Active topology marker')
    for folder in [config, *list((server / 'LogServerPlans').glob('*'))]:
        if (folder / 'RunState/Stack.lock').exists(): raise ValueError('Active log stack marker')
    if input('All writers stopped, external callers reviewed? Type BACKUP CONFIG: ') != 'BACKUP CONFIG': return
    backup = Path(tempfile.mkdtemp(prefix='LegacyConfig-', dir=server))
    originals = {path: path.read_bytes() for path in paths}
    for path, data in originals.items():
        (backup / path.name).write_bytes(data)
    if any(path.read_bytes() != data or (backup / path.name).read_bytes() != data for path, data in originals.items()):
        raise ValueError('Backup verification failed')
    removed = []
    try:
        for path in paths:
            path.unlink()
            removed.append(path)
        if planner.plan(config, server / 'AuditLogs', True) != entries: raise ValueError('Plan changed')
    except BaseException:
        for path in removed:
            with path.open('xb') as f: f.write(originals[path])
        raise
    print('[BACKUP]', backup)

if __name__ == '__main__': main()
