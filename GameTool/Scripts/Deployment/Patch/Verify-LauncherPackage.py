"""Conservative package audit; not a general secret scanner."""
import pathlib, sys, re, stat

def verify(root):
    for p in root.rglob('*'):
        st = p.lstat()
        if p.is_symlink() or getattr(st, 'st_file_attributes', 0) & 1024:
            raise ValueError(f'Link: {p}')
        if not p.is_file():
            continue
        rel = p.relative_to(root).as_posix()
        if p.suffix.lower() in {'.pfx','.p12','.key','.xlsx','.sql'} or (p.suffix.lower()=='.pem' and rel!='Security/patch-public.pem'):
            raise ValueError(f'Forbidden package file: {rel}')
        if p.name.lower() in {'dropgroup.json','monstercurrency.json','monsterexp.json','bossaction.json','rankrule.json','petfood.json'} and rel.startswith('GameData/'):
            raise ValueError(f'Server table: {rel}')
        if p.suffix.lower() in {'.json','.txt','.pem','.config','.xml','.ini','.yaml','.yml','.env'}:
            with p.open('rb') as f:
                tail=b''
                while True:
                    chunk=f.read(65536)
                    if not chunk: break
                    data=tail+chunk
                    if re.search(rb'-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----',data.replace(b'\x00',b'')):
                        raise ValueError(f'Private key marker: {rel}')
                    tail=data[-256:]

if __name__=='__main__':
    root=pathlib.Path(sys.argv[1])
    if not root.is_dir(): raise SystemExit('Package missing')
    verify(root)
    print('Package audit passed')
