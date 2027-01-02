"""Verify a fresh binary-only server publish (not a secret scanner)."""
import argparse
import json
import os
from pathlib import Path
import stat

ROLES = ('AccountServer', 'GatewayServer', 'ZoneServer', 'PatchServer', 'LogServer')
RIDS = ('win-x64', 'linux-x64', 'linux-arm64')

def verify(root, role, rid):
    root = Path(root)
    def check(p):
        s = p.lstat()
        if stat.S_ISLNK(s.st_mode) or getattr(s, 'st_file_attributes', 0) & 1024:
            raise ValueError(f'Link forbidden: {p}')
        if not (stat.S_ISDIR(s.st_mode) or stat.S_ISREG(s.st_mode)):
            raise ValueError(f'Unexpected node: {p}')
    check(root)
    if not root.is_dir():
        raise ValueError('Not a directory')
    names = set()
    for directory, dirs, files in os.walk(root, followlinks=False):
        for name in dirs + files:
            p = Path(directory) / name
            check(p)
            rel = p.relative_to(root).as_posix()
            key = rel.casefold()
            if key in names:
                raise ValueError(f'Case collision: {rel}')
            names.add(key)
            if name.casefold() in ('gamedata', 'assets', 'patchstore', 'secrets', 'config') or p.suffix.lower() in ('.pem', '.key', '.pfx', '.p12', '.xlsx', '.sql', '.cs', '.csproj'):
                raise ValueError(f'Forbidden publish content: {rel}')
            if name.lower().startswith('appsettings') or name.lower().endswith('.features.json'):
                raise ValueError(f'External configuration required: {rel}')
            if name.startswith('Game.') and any(name.startswith('Game.' + other + '.') or name == 'Game.' + other for other in ROLES if other != role):
                raise ValueError(f'Unexpected server: {rel}')
    base = 'Game.' + role
    for name in (base + '.dll', base + '.deps.json', base + '.runtimeconfig.json', base + ('.exe' if rid.startswith('win-') else '')):
        p = root / name
        if not p.is_file() or not p.stat().st_size:
            raise ValueError(f'Missing or empty: {name}')
    runtime = json.loads((root / (base + '.runtimeconfig.json')).read_text(encoding='utf-8-sig'))
    if runtime.get('runtimeOptions', {}).get('tfm') != 'net8.0':
        raise ValueError('Expected net8.0')

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--root', required=True)
    p.add_argument('--role', choices=ROLES, required=True)
    p.add_argument('--rid', choices=RIDS, required=True)
    a = p.parse_args()
    verify(a.root, a.role, a.rid)
    print('PASS package structure:', a.role, a.rid)
