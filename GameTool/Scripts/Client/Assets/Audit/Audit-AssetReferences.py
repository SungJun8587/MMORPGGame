"""Read-only landscape image reference audit. No deletion or relocation."""
import argparse, hashlib, json, os, re, sys
from pathlib import Path
from collections import defaultdict

IMAGES={'.png','.jpg','.jpeg','.webp','.bmp','.tga','.dds','.gif'}
TEXT={'.cs','.json','.xml','.csproj','.props','.targets','.py','.bat','.ps1','.txt','.md','.yaml','.yml','.csv','.gltf','.atlas','.fnt'}
SKIP={'.git','.vs','bin','obj','reports','assetquarantine','__pycache__','node_modules'}
def walk(root):
    for base, dirs, names in os.walk(root, followlinks=False):
        dirs[:]=[d for d in dirs if d.casefold() not in SKIP and not (Path(base)/d).is_symlink()]
        for n in names:
            p=Path(base)/n
            if not p.is_symlink(): yield p
def audit(root):
    assets=root/'GameViewer'/'Assets'
    maps=assets/'Maps'
    if not maps.is_dir(): raise ValueError(f'Missing maps: {maps}')
    files=list(walk(root))
    errors=[]; expected={}; missing=[]; regions=[]; texts=[]
    def rel(p): return p.relative_to(root).as_posix()
    def load(p): return json.loads(p.read_text(encoding='utf-8-sig'))
    for p in files:
        if p.suffix.lower() in TEXT and p.name != 'Audit-AssetReferences.py':
            try: texts.append((rel(p),p.read_text(encoding='utf-8-sig').replace('\\','/').casefold()))
            except (OSError,UnicodeError) as e: errors.append(f'{rel(p)}: {e}')
    for ground in sorted(maps.glob('Zone*/Ground')):
        catalog=ground/'Layers.json'
        try:
            layers=load(catalog)['Layers']
            for layer in layers:
                folder=layer['Folder']
                if folder and not re.fullmatch(r'[A-Za-z0-9_-]+',folder): raise ValueError('Invalid Folder')
                region=ground/folder
                manifest=region/'Landscape.json'
                try:
                    d=load(manifest)
                    w,h,ppu=(d.get('Width',140),d.get('Height',110),d.get('PixelsPerUnit',16))
                    if not all(type(v) is int for v in (w,h,ppu)) or not (1<=w<=500 and 1<=h<=500 and ppu in (4,8,16)): raise ValueError('Invalid dimensions')
                    cols=(w*ppu+1023)//1024; rows=(h*ppu+1023)//1024
                    empty=d.get('EmptyChunks',[])
                    if not isinstance(empty,list) or any(type(i) is not int or not 0<=i<cols*rows for i in empty) or len(set(empty))!=len(empty): raise ValueError('Invalid EmptyChunks')
                    regions.append(rel(region))
                    for i in range(cols*rows):
                        if i in empty: continue
                        name=f'{i//cols:03}_{i%cols:03}.png'
                        for p,kind in [(region/name,'chunk'),(region/'LOD'/name,'lod')]:
                            expected[rel(p).casefold()]=kind
                            if not p.is_file(): missing.append({'path':rel(p),'kind':kind})
                except (OSError,ValueError,TypeError,KeyError) as e: errors.append(f'{rel(manifest)}: {e}')
        except (OSError,ValueError,TypeError,KeyError) as e: errors.append(f'{rel(catalog)}: {e}')
    records=[]; hashes=defaultdict(list)
    for p in files:
        if not p.is_relative_to(maps) or p.suffix.lower() not in IMAGES: continue
        r=rel(p); key=r.casefold(); name=p.name.casefold()
        refs=[n for n,t in texts if name in t]
        kind=expected.get(key)
        # Filename matches are deliberately conservative; numbered chunks may collide.
        dynamic=bool(re.fullmatch(r'\d+(?:_\d+)?',p.stem) or any(x.casefold() in {'foreground','atlases','motion','lod','startingvillageconcept'} for x in p.parts))
        status='manifest_expected' if kind else 'literal_reference' if refs else 'dynamic_review' if dynamic else 'unresolved_review'
        try:
            with p.open('rb') as f: digest=hashlib.file_digest(f,'sha256').hexdigest()
            size=p.stat().st_size
        except OSError as e: errors.append(f'{r}: {e}'); continue
        records.append({'path':r,'bytes':size,'sha256':digest,'status':status,'references':refs})
        hashes[digest].append(r)
    groups=[{'sha256':h,'paths':v} for h,v in hashes.items() if len(v)>1]
    summary={}
    for r in records:
        s=summary.setdefault(r['status'],{'files':0,'bytes':0}); s['files']+=1;s['bytes']+=r['bytes']
    return {'root':str(root),'summary':summary,'regions':regions,'missing_expected':missing,'duplicate_groups':groups,'images':records,'errors':errors,'limitations':'Read-only. Literal filename matches may overprotect; dynamic paths, binary references and atlas logical sprite keys are not fully resolved. Missing LOD may be optional. No deletion approval.'}
def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--root',type=Path,default=Path(__file__).resolve().parents[5])
    p.add_argument('-o','--output',type=Path)
    a=p.parse_args()
    try:
        root=a.root.resolve(); result=audit(root)
        out=a.output or root/'GameTool/Reports/Client/Assets/AssetReferenceAudit.json'
        out.parent.mkdir(parents=True,exist_ok=True)
        out.write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
        print(json.dumps(result['summary'],indent=2)); print(f'Report: {out}')
        return 2 if result['errors'] else 0
    except (OSError,ValueError) as e: print(f'Audit failed: {e}',file=sys.stderr); return 1
if __name__=='__main__': sys.exit(main())
