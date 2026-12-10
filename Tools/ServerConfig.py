"""Generate a conservative single-Gateway configuration bundle, not a runtime secret store."""
import json, os, re, stat, tempfile, shutil
from pathlib import Path

ROLES = ('AccountServer','GatewayServer','ZoneServer','PatchServer')
TEMPLATES = Path(__file__).resolve().parent.parent / 'Deploy' / 'Templates'

def load(path):
    def unique(pairs):
        d = {}; seen = set()
        for k,v in pairs:
            if k.casefold() in seen: raise ValueError('Duplicate JSON key')
            seen.add(k.casefold()); d[k] = v
        return d
    return json.loads(Path(path).read_text(encoding='utf-8-sig'), object_pairs_hook=unique,
                      parse_constant=lambda _: (_ for _ in ()).throw(ValueError('Invalid JSON number')))

def require(ok, message):
    if not ok: raise ValueError(message)

def secret(v):
    return isinstance(v,str) and len(v)>=32 and not any(c.isspace() for c in v) and 'change_me' not in v.lower()

def build(s, release):
    require(isinstance(s,dict) and set(s)=={'accountDb','gatewayDb','accountSecret','gatewayKey','zoneSecret'}, 'Invalid secrets fields')
    for k in ('accountDb','gatewayDb'):
        require(isinstance(s[k],str) and bool(s[k].strip()) and 'change_me' not in s[k].lower(), 'Database connection required')
    keys=[s[k] for k in ('accountSecret','gatewayKey','zoneSecret')]
    require(all(map(secret,keys)) and len(set(keys))==3,'Three distinct secrets of at least 32 characters required')
    require(isinstance(release,str) and re.fullmatch('[0-9a-f]{64}',release),'Invalid release ID')
    a,g,z,p=[load(TEMPLATES/(r+'.json')) for r in ROLES]
    a['Account'].update(GameDB=s['accountDb'],AuthSecret=keys[0],GatewayKey=keys[1])
    g.update(GameDB=s['gatewayDb'],AuthSecret=keys[0],ZoneAuthSecret=keys[2])
    z['AuthSecret']=keys[2]; p['Patch']['Release']=release
    return {'AccountServer/appsettings.json':a,'GatewayServer/Config/gatewayserver_config.json':g,
            'GatewayServer/GatewayServer.Features.json':{'Account':{'Endpoint':a['Urls'],'GatewayKey':keys[1],'TicketOnly':False}},
            'ZoneServer/Config/zoneserver_config.json':z,'ZoneServer/ZoneServer.Features.json':{},'PatchServer/appsettings.json':p}

def verify(root):
    root=Path(root)
    a=load(root/'AccountServer/appsettings.json'); g=load(root/'GatewayServer/Config/gatewayserver_config.json'); z=load(root/'ZoneServer/Config/zoneserver_config.json'); p=load(root/'PatchServer/appsettings.json'); f=load(root/'GatewayServer/GatewayServer.Features.json')
    s=dict(accountDb=a['Account']['GameDB'],gatewayDb=g['GameDB'],accountSecret=a['Account']['AuthSecret'],gatewayKey=a['Account']['GatewayKey'],zoneSecret=z['AuthSecret'])
    expected=build(s,p['Patch']['Release'])
    for name,value in expected.items():
        path=root/name
        require(load(path)==value,'Configuration differs from supported baseline: '+name)
        for node in (path,*path.parents):
            st=node.lstat(); require(not stat.S_ISLNK(st.st_mode) and not getattr(st,'st_file_attributes',0)&1024,'Link forbidden')
        if os.name!='nt': require(path.stat().st_mode & 0o077 == 0,'Configuration permissions must be private')
    return expected

def initialize(output, secrets, release):
    output=Path(output).absolute(); require(not os.path.lexists(output),'Output already exists')
    values=build(load(secrets),release)
    # Reserve final directory exclusively; never replace an existing bundle.
    output.mkdir(mode=0o700)
    try:
        for name,value in values.items():
            p=output/name; p.parent.mkdir(parents=True,exist_ok=True,mode=0o700)
            with os.fdopen(os.open(p,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600),'w',encoding='utf-8') as f:
                json.dump(value,f,indent=2); f.write('\n')
        verify(output)
    except BaseException:
        shutil.rmtree(output); raise
