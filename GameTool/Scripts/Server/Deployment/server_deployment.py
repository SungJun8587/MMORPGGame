"""Assemble a fresh, single-host deployment; never authorize automatic restart."""
# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)

import argparse, hashlib, json, os, runpy, shutil, subprocess, tempfile
from pathlib import Path
import server_data_bundle as B
import manage_asset_manifest as A
import manage_game_data_manifest as D
from create_patch_release import digest
from server_config_bundle import load, require
V = runpy.run_path(str(_scripts / 'Client' / 'Deployment' / 'Patch' / 'Verify-ServerPackage.py'))
ROLES = tuple(role for role in V['ROLES'] if role != 'LogServer')

def inventory(root):
    B.no_links(root)
    result = {}; seen = set()
    for p in sorted(root.rglob('*')):
        B.no_links(p)
        name = p.relative_to(root).as_posix()
        require(name.casefold() not in seen, 'Case collision'); seen.add(name.casefold())
        require(p.is_dir() or p.is_file(), 'Invalid node')
        if p.is_file(): result[name] = (p.stat().st_size, digest(p))
    return result

def release(store, rid, key, expected):
    require(A.HEX.fullmatch(rid), 'Invalid release ID')
    folder = store/'releases'/rid
    raw = folder/'release.json'; sig = folder/'release.sig'
    for p in (raw,sig,key): B.no_links(p); require(p.is_file(), 'Missing metadata')
    require(raw.stat().st_size <= 16*1024*1024 and 0 < sig.stat().st_size <= 16384, 'Metadata size')
    require(digest(raw)==rid, 'Release hash mismatch')
    subprocess.run(['openssl','dgst','-sha256','-verify',str(key),'-signature',str(sig),str(raw)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    m=load(raw)
    require(m['schemaVersion']==2 and type(m['releaseSequence']) is int and 1<=m['releaseSequence']<=2**63-1,'Release schema')
    require(m['dataVersion']==expected,'Client version mismatch')
    require(len(m['files'])<=100000,'Too many files')
    seen=set(); total=0
    with tempfile.TemporaryDirectory() as tmp:
        stage=Path(tmp)
        for r in m['files']:
            name=A.safe_path(r['path']); prefix,sep,rel=name.partition('/')
            require(sep and prefix in ('GameData','Assets') and name.casefold() not in seen,'Invalid path'); seen.add(name.casefold())
            require(type(r['size']) is int and 0<=r['size']<=8*1024**3 and A.HEX.fullmatch(r['sha256']),'Invalid blob')
            total+=r['size']; require(total<=64*1024**3,'Release too large')
            blob=store/'blobs'/r['sha256']; B.no_links(blob)
            require(blob.is_file() and blob.stat().st_size==r['size'] and digest(blob)==r['sha256'],'Blob mismatch')
            dest=stage/name; dest.parent.mkdir(parents=True,exist_ok=True); shutil.copyfile(blob,dest)
        require(D.verify(stage/'GameData','client')['dataVersion']==expected,'Public data mismatch')
        require(A.verify(stage/'Assets')['assetVersion']==m['assetVersion'],'Asset mismatch')
    return m

def assemble(binary, data, store, output, key, rid):
    binary,data,store,output,key=map(lambda p:Path(p).absolute(),(binary,data,store,output,key))
    B.no_links(output.parent)
    require(not os.path.lexists(output),'Output exists')
    for src in (binary,data,store):
        require(src!=output and src not in output.parents and output not in src.parents,'Overlapping paths')
        inventory(src)
    versions=B.verify(data); release_id=load(data/'PatchServer/appsettings.json')['Patch']['Release']
    m=release(store,release_id,key,versions['ExpectedClientVersion'])
    for role in ROLES: V['verify'](binary/role,role,rid)
    include_log = (binary/'LogServer').exists()
    if include_log: V['verify'](binary/'LogServer','LogServer',rid)
    output.mkdir(mode=0o700)
    try:
        for role in ROLES:
            shutil.copytree(binary/role,output/role)
            for p in (data/role).rglob('*'):
                if p.is_file():
                    target=output/role/p.relative_to(data/role); target.parent.mkdir(parents=True,exist_ok=True)
                    require(not target.exists(),'Config collision'); shutil.copy2(p,target)
        if include_log: shutil.copytree(binary/'LogServer',output/'LogServer')
        # Only selected signed release and referenced blobs; no private keys or unrelated releases.
        dest=output/'PatchStore'; (dest/'blobs').mkdir(parents=True)
        folder=dest/'releases'/release_id; folder.mkdir(parents=True)
        for name in ('release.json','release.sig'): shutil.copyfile(store/'releases'/release_id/name,folder/name)
        for h in {r['sha256'] for r in m['files']}: shutil.copyfile(store/'blobs'/h,dest/'blobs'/h)
        require(B.verify(output)==versions,'Data changed')
        release(dest,release_id,key,versions['ExpectedClientVersion'])
        manifest={'schemaVersion':1,'rid':rid,'release':release_id,'versions':versions,'files':inventory(output)}
        with (output/'DeploymentManifest.json').open('x',encoding='utf-8') as f: json.dump(manifest,f,indent=2)
        verify(output,key)
    except BaseException:
        shutil.rmtree(output); raise

def verify(root,key):
    root=Path(root).absolute(); key=Path(key).absolute(); B.no_links(root/'DeploymentManifest.json')
    m=load(root/'DeploymentManifest.json'); actual=inventory(root); actual.pop('DeploymentManifest.json')
    require(m['schemaVersion']==1 and m['rid'] in V['RIDS'],'Manifest schema')
    require({k:list(v) for k,v in actual.items()}==m['files'],'Deployment inventory mismatch')
    versions=B.verify(root); require(versions==m['versions'],'Version mismatch')
    require(load(root/'PatchServer/appsettings.json')['Patch']['Release']==m['release'],'Release mismatch')
    release(root/'PatchStore',m['release'],key,versions['ExpectedClientVersion'])

if __name__=='__main__':
    p=argparse.ArgumentParser(); s=p.add_subparsers(dest='action',required=True)
    a=s.add_parser('assemble')
    for n in ('binary','data','store','output','key'): a.add_argument('--'+n,required=True)
    a.add_argument('--rid',choices=V['RIDS'],required=True)
    v=s.add_parser('verify'); v.add_argument('--root',required=True); v.add_argument('--key',required=True)
    args=vars(p.parse_args()); action=args.pop('action')
    try:
        (assemble if action=='assemble' else verify)(**args); print('PASS deployment validation')
    except Exception: p.exit(1,'Deployment validation failed; inspect trusted inputs and permissions.\n')
