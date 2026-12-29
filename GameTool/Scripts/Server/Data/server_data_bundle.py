"""DS07C: immutable data/config snapshot for a single Gateway baseline."""
# Resolve shared modules from their consolidated GameTool locations.
import sys as _sys
from pathlib import Path as _Path
_scripts = next(p for p in _Path(__file__).resolve().parents if p.name == "Scripts")
for _relative in ("Server/Configuration", "Server/Data", "Server/Deployment", "Server/Process", "Client/Data/Manifest", "Client/Deployment/Patch"):
    _directory = str(_scripts / _relative)
    if _directory not in _sys.path:
        _sys.path.insert(0, _directory)

import argparse, json, os, shutil, tempfile, runpy, stat
from pathlib import Path
from manage_game_data_manifest import verify as manifest_verify
from server_config_bundle import build, load, require

TOOLS = _scripts / "Client" / "Data" / "Export"

def no_links(path):
    for p in (path, *path.parents):
        s=p.lstat(); require(not stat.S_ISLNK(s.st_mode) and not getattr(s,'st_file_attributes',0)&1024,'Link forbidden')

def versions(data):
    server=manifest_verify(data,'server')
    with tempfile.TemporaryDirectory() as tmp:
        exporter=runpy.run_path(str(TOOLS/'Export-ClientData.py'))
        public=Path(tmp)/'public'
        exporter['export'](data,public,exporter['read'](TOOLS/'ClientDataPolicy.json'))
        client=manifest_verify(public,'client')['dataVersion']
    require(manifest_verify(data,'server')==server,'Data changed during export')
    return {'RequireManifest':True,'RequireClientVersion':True,'ExpectedServerVersion':server['dataVersion'],'ExpectedClientVersion':client}

def configs(secrets,release,data):
    result=build(secrets,release)
    result['GatewayServer/GatewayServer.Features.json']['Data']=data
    result['ZoneServer/ZoneServer.Features.json']['Data']={'RequireManifest':True}
    for role,name in [('GatewayServer','gatewayserver'),('ZoneServer','zoneserver')]:
        result[f'{role}/Config/{name}_config.json']['GameDataDir']='./GameData'
    return result

def verify(root):
    root=Path(root).absolute(); no_links(root)
    g=root/'GatewayServer/GameData'; z=root/'ZoneServer/GameData'
    for d in (g,z):
        no_links(d)
        for p in d.rglob('*'):
            no_links(p); require(p.is_dir() or (p.is_file() and p.suffix=='.json'),'Unexpected data file')
    data=versions(g)
    require(manifest_verify(z,'server')['dataVersion']==data['ExpectedServerVersion'],'Zone data version mismatch')
    def read(name):
        p=root/name; no_links(p)
        if os.name!='nt': require(p.stat().st_mode & 0o077==0,'Configuration permissions must be private')
        return load(p)
    a=read('AccountServer/appsettings.json')['Account']; gw=read('GatewayServer/Config/gatewayserver_config.json'); zone=read('ZoneServer/Config/zoneserver_config.json'); patch=read('PatchServer/appsettings.json')
    secrets=dict(accountDb=a['GameDB'],gatewayDb=gw['GameDB'],accountSecret=a['AuthSecret'],gatewayKey=a['GatewayKey'],zoneSecret=zone['AuthSecret'])
    for name,value in configs(secrets,patch['Patch']['Release'],data).items():
        require(read(name)==value,'Configuration mismatch: '+name)
    return data

def initialize(source,output,secrets,release):
    source=Path(source).absolute(); output=Path(output).absolute(); no_links(source); no_links(output.parent)
    require(not os.path.lexists(output),'Output already exists')
    require(source not in output.parents and output not in source.parents,'Separate source and output required')
    for p in source.rglob('*'): no_links(p)
    manifest=manifest_verify(source,'server'); entries=manifest['files']
    output.mkdir(mode=0o700)
    try:
        for role in ('GatewayServer','ZoneServer'):
            dest=output/role/'GameData'; dest.mkdir(parents=True,mode=0o700)
            for name in ['Manifest.json']+[e['path'] for e in entries]:
                p=dest/name; p.parent.mkdir(parents=True,exist_ok=True); shutil.copyfile(source/name,p)
            require(manifest_verify(dest,'server')==manifest,'Snapshot mismatch')
        data=versions(output/'GatewayServer/GameData')
        for name,value in configs(load(secrets),release,data).items():
            p=output/name; p.parent.mkdir(parents=True,exist_ok=True,mode=0o700)
            with os.fdopen(os.open(p,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600),'w',encoding='utf-8') as f:
                json.dump(value,f,indent=2); f.write('\n')
        return verify(output)
    except BaseException:
        shutil.rmtree(output); raise

if __name__=='__main__':
    p=argparse.ArgumentParser(); sub=p.add_subparsers(dest='action',required=True)
    a=sub.add_parser('initialize'); a.add_argument('--source',required=True); a.add_argument('--output',required=True); a.add_argument('--secrets',required=True); a.add_argument('--release',required=True)
    v=sub.add_parser('verify'); v.add_argument('--root',required=True)
    args=p.parse_args()
    try:
        result=initialize(args.source,args.output,args.secrets,args.release) if args.action=='initialize' else verify(args.root)
        print(json.dumps(result,indent=2))
    except Exception:
        p.exit(1,'Server data bundle validation failed; check inputs and permissions.\n')
