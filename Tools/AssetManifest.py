"""DS06A: inventory the actual published Assets tree, not the source tree."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import tempfile

NAME = 'AssetManifest.json'
HEX = re.compile(r'[0-9a-f]{64}\Z')


def safe_path(s):
    if not isinstance(s, str) or not s or any(ord(c) < 32 or c in '\\:<>"|?*' for c in s):
        raise ValueError('Invalid asset path')
    for part in s.split('/'):
        if not part or part in ('.', '..') or part.endswith(('.', ' ')) or part.split('.')[0].upper() in {'CON','PRN','AUX','NUL', *('COM'+str(i) for i in range(1,10)), *('LPT'+str(i) for i in range(1,10))}:
            raise ValueError('Invalid asset path: ' + s)
    return s


def check_node(p):
    st = p.lstat()
    if p.is_symlink() or getattr(st, 'st_file_attributes', 0) & 1024:
        raise ValueError('Link/reparse point: ' + str(p))
    return st


def version(files):
    payload = {'schemaVersion': 1, 'scope': 'assets', 'files': files}
    payload['assetVersion'] = hashlib.sha256(json.dumps(payload, ensure_ascii=False, sort_keys=True, separators=(',', ':')).encode('utf-8')).hexdigest()
    return payload


def inventory(root):
    root = Path(root)
    if not stat.S_ISDIR(check_node(root).st_mode):
        raise ValueError('Invalid Assets root')
    files, seen = [], set()
    def walk(folder):
        for p in folder.iterdir():
            rel = safe_path(p.relative_to(root).as_posix())
            st = check_node(p)
            key = rel.casefold()
            if key in seen:
                raise ValueError('Case collision: ' + rel)
            seen.add(key)
            if stat.S_ISDIR(st.st_mode):
                if key == NAME.casefold(): raise ValueError('Reserved manifest path')
                walk(p)
            elif stat.S_ISREG(st.st_mode):
                if key == NAME.casefold():
                    if rel != NAME: raise ValueError('Reserved manifest path')
                    continue
                h = hashlib.sha256()
                size = 0
                with p.open('rb') as f:
                    for chunk in iter(lambda: f.read(1024*1024), b''):
                        h.update(chunk); size += len(chunk)
                if size != st.st_size or p.stat().st_mtime_ns != st.st_mtime_ns:
                    raise ValueError('Asset changed during scan: ' + rel)
                files.append({'path': rel, 'size': size, 'sha256': h.hexdigest()})
            else: raise ValueError('Nonregular asset: ' + rel)
    walk(root)
    if not files: raise ValueError('Empty Assets tree')
    return version(sorted(files, key=lambda f: f['path']))


def unique(pairs):
    d = {}
    for k,v in pairs:
        if k in d: raise ValueError('Duplicate JSON key: ' + k)
        d[k] = v
    return d


def load(path):
    if not stat.S_ISREG(check_node(Path(path)).st_mode): raise ValueError('Invalid manifest file')
    m = json.loads(Path(path).read_text(encoding='utf-8'), object_pairs_hook=unique)
    if not isinstance(m, dict) or set(m) != {'schemaVersion','scope','files','assetVersion'} or type(m['schemaVersion']) is not int or m['schemaVersion'] != 1 or m['scope'] != 'assets' or not isinstance(m['files'], list) or not m['files']:
        raise ValueError('Invalid manifest schema')
    seen = set()
    for f in m['files']:
        if not isinstance(f, dict) or set(f) != {'path','size','sha256'}: raise ValueError('Invalid entry')
        p = safe_path(f['path'])
        if p.casefold() in seen or p.casefold() == NAME.casefold() or type(f['size']) is not int or f['size'] < 0 or not isinstance(f['sha256'], str) or not HEX.fullmatch(f['sha256']): raise ValueError('Invalid entry: '+p)
        seen.add(p.casefold())
    if any('/'.join(p.split('/')[:i]) in seen for p in seen for i in range(1,len(p.split('/')))): raise ValueError('File/directory collision')
    if m != version(sorted(m['files'], key=lambda f:f['path'])): raise ValueError('Manifest version mismatch')
    return m


def write(path, data):
    path = Path(path)
    fd, temp = tempfile.mkstemp(dir=path.parent, prefix='.asset-')
    try:
        with os.fdopen(fd,'w',encoding='utf-8',newline='\n') as f: json.dump(data,f,ensure_ascii=False,indent=2); f.write('\n')
        os.replace(temp,path)
    finally:
        if os.path.exists(temp): os.unlink(temp)


def verify(root):
    m = load(Path(root)/NAME)
    if m != inventory(root): raise ValueError('Assets inventory mismatch')
    return m


def diff(old,new):
    a,b = ({f['path']:f for f in m['files']} for m in (old,new))
    added = [b[p] for p in sorted(b.keys()-a.keys())]
    changed = [b[p] for p in sorted(a.keys() & b.keys()) if a[p]!=b[p]]
    removed = sorted(a.keys()-b.keys())
    return {'schemaVersion':1,'fromVersion':old['assetVersion'],'toVersion':new['assetVersion'],'added':added,'changed':changed,'removed':removed,'downloadBytes':sum(f['size'] for f in added+changed)}


if __name__ == '__main__':
    p=argparse.ArgumentParser(); sub=p.add_subparsers(dest='action',required=True)
    for action in ('generate','verify'):
        s=sub.add_parser(action); s.add_argument('--root',type=Path,required=True)
    s=sub.add_parser('diff'); s.add_argument('--old',type=Path,required=True); s.add_argument('--new',type=Path,required=True); s.add_argument('--output',type=Path,required=True)
    args=p.parse_args()
    if args.action=='diff':
        if args.output.exists(): raise ValueError('Diff output already exists')
        result=diff(load(args.old),load(args.new)); write(args.output,result); print(result['downloadBytes'])
    else:
        result=inventory(args.root) if args.action=='generate' else verify(args.root)
        if args.action=='generate': write(args.root/NAME,result)
        print(result['assetVersion'],len(result['files']))
