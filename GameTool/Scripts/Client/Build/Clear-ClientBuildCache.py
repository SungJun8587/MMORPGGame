"""Offline cache maintenance. Close IDE and stop all builds before --apply."""
import argparse
import pathlib
import re
import shutil
import time


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--root', type=pathlib.Path, required=True, help='MMORPGGame repository root')
    p.add_argument('--days', type=int, default=14)
    p.add_argument('--max-mib', type=int, default=2048)
    p.add_argument('--apply', action='store_true')
    p.add_argument('--offline', action='store_true', help='Confirm all builds and IDEs are stopped')
    a = p.parse_args()
    if a.days < 0 or a.max_mib < 0 or (a.apply and not a.offline):
        p.error('Nonnegative limits required; --apply requires --offline')
    repo = a.root.resolve()
    if not (repo / 'GameTool' / 'GameTool.csproj').is_file():
        p.error('--root must be the MMORPGGame repository')
    obj = repo / 'GameViewer' / 'App' / 'obj'
    now = time.time()
    entries = []
    for folder, pattern in [('ClientPublicCache', r'(?:[0-9a-f]{64}(?:-repair-[\w-]+)?|stage-[\w-]+|[0-9a-f-]{36}\.txt)'), ('ClientPublic', r'[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}')]:
        root = obj / folder
        if not root.exists():
            continue
        if root.resolve() != root.absolute():
            raise RuntimeError('Redirected cache root: ' + str(root))
        for path in root.iterdir():
            if not re.fullmatch(pattern, path.name) or path.is_symlink() or path.resolve() != path.absolute():
                continue
            children = list(path.rglob('*')) if path.is_dir() else [path]
            if any(x.is_symlink() or x.resolve() != x.absolute() for x in children):
                continue
            size = sum(x.stat().st_size for x in children if x.is_file())
            stamp = max([path.stat().st_mtime] + [x.stat().st_mtime for x in children])
            entries.append((stamp, size, path))
    total = sum(e[1] for e in entries)
    for stamp, size, path in sorted(entries):
        if now - stamp < a.days * 86400 and total <= a.max_mib * 1048576:
            continue
        print(('DELETE' if a.apply else 'WOULD DELETE'), path, size)
        if a.apply:
            if path.is_dir(): shutil.rmtree(path)
            else: path.unlink()
        total -= size
    print('Remaining estimated managed bytes:', total)
    print('sync-state and locks preserved; never remove while builds are active.')


if __name__ == '__main__':
    main()
