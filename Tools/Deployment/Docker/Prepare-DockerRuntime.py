"""Create a separate, loopback-only Docker development topology; never modify source."""
import argparse
import json
from pathlib import Path
import tempfile
import os


def prepare(source, output):
    source, output = source.resolve(), output.resolve()
    if output.exists() or source == output or source in output.parents:
        raise ValueError('Output must be a new directory outside source config')
    names = ('Infrastructure.json', 'ServerTopology.json', 'ServerDefaults.json', 'ServerSecrets.json')
    docs = {name: json.loads((source / name).read_text(encoding='utf-8-sig')) for name in names}
    infra, topo, defaults = (docs[n] for n in names[:3])
    active = [(g, c) for g in topo['Groups'] if g['Enabled'] for c in g['Channels'] if c['Enabled']]
    if len(active) != 1 or (active[0][0]['GroupId'], active[0][1]['ChannelId']) != (1, 1):
        raise ValueError('Only group 1/channel 1 is supported')
    channel = active[0][1]
    if len(channel['Gateways']) != 1 or len(channel['Zones']) != 1:
        raise ValueError('Exactly one gateway and zone required')
    gw = channel['Gateways'][0]
    if gw['GatewayId'] != 101 or channel['Zones'][0]['ZoneId'] != 1 or channel['Zones'][0]['GatewayId'] != 101:
        raise ValueError('Unexpected gateway/zone identifiers')
    if any(gw[k] != '127.0.0.1' for k in ('Host', 'ClientBind', 'ZoneBind')):
        raise ValueError('Loopback gateway required')
    if topo['Global']['AccountServer']['Endpoint'] != 'https://localhost:7443':
        raise ValueError('Expected local HTTPS endpoint')
    dev = defaults['Development']
    if not dev['EnableSplitAccountDatabase'] or not dev['EnableManagedDatabaseNames'] or any(dev.get(k, False) for k in ('EnableProcessRehearsal', 'EnableConcurrentProcessRehearsal', 'EnableGroupClaimDiagnostic')):
        raise ValueError('Managed split development only, no diagnostic/rehearsal')
    dev['EnableDockerDevelopment'] = True
    dev['ScopedRecoveryRoot'] = '/runtime/recovery'
    for kind in ('MySql', 'Redis'):
        for store in infra[kind].values():
            if store['Host'] not in ('127.0.0.1', 'host.docker.internal'):
                raise ValueError('Unexpected store host')
            store['Host'] = 'host.docker.internal'
    for role in ('GatewayServer', 'ZoneServer'):
        defaults[role]['Options']['GameDataDir'] = '/gamedata'
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        stage = Path(tmp) / 'config'
        stage.mkdir()
        for name, doc in docs.items():
            (stage / name).write_text(json.dumps(doc, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
        os.rename(stage, output)
    print('[PASS] Docker runtime config:', output)

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--config', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    a = p.parse_args()
    prepare(a.config, a.output)
