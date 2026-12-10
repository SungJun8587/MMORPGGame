"""Print Gateway Data settings without editing secrets or feature files."""
import argparse, json, pathlib, tempfile, runpy
from GameDataManifest import verify

if __name__ == '__main__':
    p = argparse.ArgumentParser()
    p.add_argument('--source', type=pathlib.Path, required=True)
    args = p.parse_args()
    source = args.source.resolve()
    server = verify(source, 'server')['dataVersion']
    exporter = runpy.run_path(str(pathlib.Path(__file__).with_name('Export-ClientData.py')))
    with tempfile.TemporaryDirectory() as temp:
        out = pathlib.Path(temp) / 'public'
        exporter['export'](source, out, exporter['read'](pathlib.Path(__file__).with_name('ClientDataPolicy.json')))
        client = verify(out, 'client')['dataVersion']
        if verify(source, 'server')['dataVersion'] != server:
            raise ValueError('Source changed during export')
    print(json.dumps({'Data': {'RequireManifest': True, 'RequireClientVersion': True,
        'ExpectedServerVersion': server, 'ExpectedClientVersion': client}}, indent=2))
