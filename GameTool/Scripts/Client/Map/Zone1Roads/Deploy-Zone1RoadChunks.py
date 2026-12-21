"""Offline deployment. Close GameViewer and GameTool before use."""
import argparse, json, shutil, tempfile, os, hashlib, uuid
from pathlib import Path
from PIL import Image

def validate(folder):
    land=json.loads((folder/'Landscape.json').read_text(encoding='utf-8-sig'))
    w,h=(round(land[k]*land['PixelsPerUnit']) for k in ('Width','Height'))
    if not 0<w<=8192 or not 0<h<=8192: raise ValueError('Invalid dimensions')
    expected={'Landscape.json'}
    for y in range(0,h,1024):
        for x in range(0,w,1024):
            name=f'{y//1024:03}_{x//1024:03}.png'; cw,ch=min(1024,w-x),min(1024,h-y)
            for prefix,size in [('',(cw,ch)),('LOD/',(max(1,cw//4),max(1,ch//4)))]:
                rel=prefix+name; expected.add(rel)
                with Image.open(folder/rel) as im:
                    if im.format!='PNG' or im.size!=size or im.mode!='RGBA': raise ValueError(rel+' invalid image')
                    im.load()
    actual={p.relative_to(folder).as_posix() for p in folder.rglob('*') if p.is_file()}
    if actual!=expected or any(p.is_symlink() for p in folder.rglob('*')): raise ValueError('Unexpected or missing files')
    return land

def digest(folder):
    return {p.relative_to(folder).as_posix():hashlib.sha256(p.read_bytes()).hexdigest() for p in folder.rglob('*') if p.is_file()}

def deploy(source,target,backups):
    source,target,backups=map(Path,(source,target,backups))
    if source.resolve()==target.resolve(): raise ValueError('Source equals target')
    if validate(source)!=validate(target): raise ValueError('Landscape mismatch')
    backups.mkdir(parents=True,exist_ok=True)
    lock=target.parent/'.zr21-road-deploy.lock'
    fd=os.open(lock,os.O_CREAT|os.O_EXCL|os.O_WRONLY)
    os.close(fd)
    token=uuid.uuid4().hex; backup=backups/token; stage=target.parent/('.road-stage-'+token); old=target.parent/('.road-old-'+token)
    try:
        shutil.copytree(source,stage); validate(stage)
        if digest(source)!=digest(stage): raise ValueError('Stage hash mismatch')
        shutil.copytree(target,backup)
        if digest(target)!=digest(backup): raise ValueError('Backup hash mismatch')
        target.rename(old)
        try: stage.rename(target)
        except BaseException:
            old.rename(target); raise
        shutil.rmtree(old)
        return backup
    finally:
        if stage.exists(): shutil.rmtree(stage)
        lock.unlink()

def main():
    p=argparse.ArgumentParser(); p.add_argument('action',choices=['apply','restore']); p.add_argument('source',type=Path); p.add_argument('--confirm',action='store_true'); a=p.parse_args()
    if not a.confirm: p.error('Close game and editor, then specify --confirm')
    here=Path(__file__).resolve().parent; target=here.parents[4]/'GameViewer/Assets/Maps/Zone1/Ground/ZR02VisualRoad'; backups=here/'RoadBackups'
    if a.action=='restore' and a.source.resolve().parent!=backups.resolve(): p.error('Select a direct RoadBackups child')
    print('Previous version backed up:',deploy(a.source,target,backups))
if __name__=='__main__': main()
