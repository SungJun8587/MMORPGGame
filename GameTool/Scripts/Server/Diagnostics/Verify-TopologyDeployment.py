"""Read-only CFG11 preflight. No credentials printed, no DB writes or server starts."""
import argparse, json, socket, os, sys
from pathlib import Path

def inspect(config, binary, tcp=False):
    def load(name):
        return json.loads((config / (name + '.json')).read_text(encoding='utf-8-sig'))
    t, i, d, s = map(load, ('ServerTopology','Infrastructure','ServerDefaults','ServerSecrets'))
    checks=[]
    def check(name, ok, detail=''):
        checks.append(dict(check=name, ok=bool(ok), detail=detail))
    active=[]; ports=set(); ids=set(); scopes=set()
    refs=[('MySql',t['Global']['AccountDB']),('Redis',t['Global']['Redis'])]
    for g in t['Groups']:
        refs.extend([('MySql',g['GameDB']),('Redis',g['Redis'])])
        for c in g['Channels']:
            scope=(g['GroupId'],c['ChannelId'])
            check('unique channel '+str(scope),scope not in scopes); scopes.add(scope)
            enabled=g['Enabled'] and c['Enabled']
            local_ids=set()
            for gw in c['Gateways']:
                gid=gw['GatewayId']; check('unique gateway '+str(gid),gid not in ids); ids.add(gid); local_ids.add(gid)
                for key in ('ClientPort','ZonePort'):
                    port=gw[key]; check('reserved port '+str(port),isinstance(port,int) and 1<=port<=65535 and port not in ports); ports.add(port)
                if enabled: active.append((scope,gid))
            for z in c['Zones']:
                check('zone gateway reference '+str(scope),z['GatewayId'] in local_ids)
    for kind, ref in sorted(set(refs)):
        entry=i[kind][ref]; env=entry.get('PasswordEnv')
        if env: check(kind+' '+ref+' credential present',bool(os.environ.get(env)), 'environment presence only')
        if tcp:
            try:
                with socket.create_connection((entry['Host'],entry['Port']),timeout=2): pass
                check(kind+' '+ref+' TCP',True,'TCP only; authentication not tested')
            except OSError: check(kind+' '+ref+' TCP',False,'TCP connection failed')
    for key in ('GatewayKeyEnv','ZoneAuthSecretEnv','AccountAuthSecretEnv'):
        check(key+' present',bool(os.environ.get(s[key])), 'environment presence only')
    for role in ('Account','Gateway','Zone','Patch'):
        name='Game.'+role+'Server.exe'; check(name,(binary/name).is_file(),'file presence only')
    # Proposals reserve existing configured ports and IDs, including disabled channels.
    proposal_id=next((n for n in range(101,65536) if n not in ids),None)
    from urllib.parse import urlparse
    for role in ('AccountServer','PatchServer'):
        u=urlparse(t['Global'][role]['Endpoint']); ports.add(u.port or (443 if u.scheme=='https' else 80))
    pair=next(((n,n+100) for n in range(7000,9000) if n not in ports and n+100 not in ports),None)
    return dict(checks=checks, activeGateways=active, proposal=dict(gatewayId=proposal_id,ports=pair), productionReady=False, limitations=['No DB authentication, schema or Redis command checks','No channel transfer or recovery replay certification','Proposal is not applied; OS/remote port availability not checked'])

def main():
    p=argparse.ArgumentParser(); p.add_argument('--config',type=Path,required=True); p.add_argument('--bin',type=Path,required=True); p.add_argument('--tcp',action='store_true'); a=p.parse_args()
    try: result=inspect(a.config,a.bin,a.tcp)
    except (OSError,ValueError,KeyError,TypeError) as e:
        print(json.dumps({'error':type(e).__name__,'productionReady':False})); return 2
    print(json.dumps(result,ensure_ascii=True,indent=2)); return 0 if all(c['ok'] for c in result['checks']) else 1
if __name__=='__main__': sys.exit(main())
