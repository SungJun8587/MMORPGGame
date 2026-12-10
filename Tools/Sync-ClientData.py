"""Synchronize reviewed JSON only; never copy raw server data or delete unrelated assets."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile


def same_content(left, right):
    # Exact byte comparison; avoids two SHA-256 calculations and exits early.
    if left.stat().st_size != right.stat().st_size:
        return False
    with left.open('rb') as a, right.open('rb') as b:
        while True:
            chunk = a.read(1024 * 1024)
            if chunk != b.read(1024 * 1024):
                return False
            if not chunk:
                return True


def atomic(path, writer):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(dir=path.parent)
    os.close(fd)
    try:
        writer(Path(name))
        os.replace(name, path)
    finally:
        if os.path.exists(name):
            os.unlink(name)


def safe(root, name):
    p = root / name
    if Path(name).is_absolute() or '..' in Path(name).parts or p.suffix.lower() != '.json' or root not in p.resolve().parents:
        raise ValueError('Unsafe managed path: ' + name)
    return p


def sync(stage, destination, state):
    stage, destination, state = stage.resolve(), destination.resolve(), state.resolve()
    if not stage.is_dir() or stage == destination or stage in destination.parents or destination in stage.parents:
        raise ValueError('Invalid stage or destination')
    state.mkdir(parents=True, exist_ok=True)
    key = hashlib.sha256(os.path.normcase(str(destination)).encode()).hexdigest()
    ledger = state / (key + '.json')
    lock = state / (key + '.lock')
    # Fail closed on simultaneous writers; a crash may require manual lock removal.
    lock.mkdir()
    try:
        files = {p.relative_to(stage).as_posix(): p for p in stage.rglob('*.json') if p.is_file()}
        if not files:
            raise ValueError('Empty public data stage')
        old = set(json.loads(ledger.read_text(encoding='utf-8'))) if ledger.exists() else set()
        for name in old | files.keys():
            safe(destination, name)
        # Record pending ownership before writes so interrupted runs can recover.
        atomic(ledger, lambda p: p.write_text(json.dumps(sorted(old | files.keys())), encoding='utf-8'))
        copied = skipped = removed = 0
        for name, src in sorted(files.items()):
            dst = safe(destination, name)
            if dst.is_file() and same_content(src, dst):
                skipped += 1
            else:
                atomic(dst, lambda p: shutil.copyfile(src, p))
                copied += 1
        for name in sorted(old - files.keys()):
            dst = safe(destination, name)
            if dst.is_file():
                dst.unlink()
                removed += 1
        atomic(ledger, lambda p: p.write_text(json.dumps(sorted(files)), encoding='utf-8'))
        print(f'ClientData sync: copied={copied}, unchanged={skipped}, removed={removed}')
    finally:
        lock.rmdir()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    for name in ('stage', 'destination', 'state'):
        parser.add_argument('--' + name, required=True, type=Path)
    args = parser.parse_args()
    sync(args.stage, args.destination, args.state)
