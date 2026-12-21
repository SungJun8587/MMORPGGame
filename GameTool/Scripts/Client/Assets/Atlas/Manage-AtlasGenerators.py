#!/usr/bin/env python3
"""List and run migrated atlas generators. No generator is run unless --run is supplied."""
import argparse, json, pathlib, subprocess, sys
HERE = pathlib.Path(__file__).resolve().parent
MANIFEST = HERE / 'AtlasGeneratorCatalog.json'

def main():
    p = argparse.ArgumentParser(description='Atlas asset generator catalog')
    p.add_argument('--list', action='store_true', help='List available generators')
    p.add_argument('--run', choices=sorted(x['id'] for x in json.loads(MANIFEST.read_text(encoding='utf-8-sig'))['generators']))
    p.add_argument('args', nargs=argparse.REMAINDER, help='Arguments passed to selected generator after --')
    a = p.parse_args()
    catalog = json.loads(MANIFEST.read_text(encoding='utf-8-sig'))['generators']
    if not a.run:
        for item in catalog: print(f"{item['id']}: {item['description']} ({item['script']})")
        return 0
    item = next(x for x in catalog if x['id'] == a.run)
    target = (HERE / item['script']).resolve()
    if target.parent != HERE.resolve() or not target.is_file():
        p.error('Invalid generator path')
    args = a.args[1:] if a.args and a.args[0] == '--' else a.args
    return subprocess.call([sys.executable, str(target), *args])

if __name__ == '__main__': sys.exit(main())
