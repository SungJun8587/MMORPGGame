"""DS04 deterministic data inventory; Python 3.8+, standard library only."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import tempfile

NAME = 'Manifest.json'


def inventory(root, scope):
    root = Path(root)
    if not root.is_dir() or root.is_symlink():
        raise ValueError('Invalid data root')
    if scope not in ('server', 'client'):
        raise ValueError('Invalid scope')
    files = []
    seen = set()
    for p in sorted(root.rglob('*'), key=lambda p: p.relative_to(root).as_posix()):
        rel = p.relative_to(root).as_posix()
        if p.is_symlink():
            raise ValueError('Symlink: ' + rel)
        if p.is_dir():
            continue
        if not p.is_file():
            raise ValueError('Not a regular file: ' + rel)
        if rel == NAME:
            continue
        if scope == 'server' and p.suffix.lower() != '.json':
            continue
        if scope == 'client' and p.suffix != '.json':
            raise ValueError('Unexpected client file: ' + rel)
        if rel.casefold() in seen or '\\' in rel or ':' in rel:
            raise ValueError('Ambiguous path: ' + rel)
        seen.add(rel.casefold())
        h = hashlib.sha256()
        size = 0
        with p.open('rb') as f:
            for chunk in iter(lambda: f.read(1024 * 1024), b''):
                size += len(chunk)
                h.update(chunk)
        files.append({'path': rel, 'size': size, 'sha256': h.hexdigest()})
    if 'hero.json' not in seen:
        raise ValueError('Missing Hero.json')
    payload = {'schemaVersion': 1, 'scope': scope, 'files': files}
    canonical = json.dumps(payload, ensure_ascii=False, sort_keys=True, separators=(',', ':')).encode('utf-8')
    payload['dataVersion'] = hashlib.sha256(canonical).hexdigest()
    return payload


def write_manifest(root, scope):
    root = Path(root)
    result = inventory(root, scope)
    fd, name = tempfile.mkstemp(prefix='.manifest-', dir=root.parent)
    try:
        with os.fdopen(fd, 'wb') as f:
            f.write((json.dumps(result, ensure_ascii=False, indent=2) + '\n').encode('utf-8'))
        os.replace(name, root / NAME)
    finally:
        if os.path.exists(name):
            os.unlink(name)
    return result


def verify(root, scope):
    root = Path(root)
    expected = inventory(root, scope)
    actual = json.loads((root / NAME).read_text(encoding='utf-8'))
    if actual != expected:
        raise ValueError('Manifest mismatch: ' + str(root))
    return expected


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['generate', 'verify'])
    parser.add_argument('--root', required=True, type=Path)
    parser.add_argument('--scope', required=True, choices=['server', 'client'])
    args = parser.parse_args()
    result = (write_manifest if args.action == 'generate' else verify)(args.root, args.scope)
    print(result['scope'], result['dataVersion'], len(result['files']))
