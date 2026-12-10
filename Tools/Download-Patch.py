"""Download to a NEW staging directory; never modify the installed client."""
import argparse, concurrent.futures, hashlib, json, pathlib, subprocess, tempfile, urllib.request, urllib.parse, shutil, time
import AssetManifest as A
import GameDataManifest as D
from PatchRelease import digest


def download(url, key, output, workers=4):
    parsed=urllib.parse.urlsplit(url)
    if parsed.scheme!='https' and not (parsed.scheme=='http' and parsed.hostname in ('localhost','127.0.0.1','::1')): raise ValueError('HTTPS required')
    if output.exists(): raise ValueError('Output must not exist')
    def get(path):
        response=urllib.request.urlopen(url.rstrip('/')+path,timeout=30)
        if response.geturl()!=url.rstrip('/')+path: response.close(); raise ValueError('Redirect refused')
        return response
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        work=pathlib.Path(tmp); stage=work/'stage'; stage.mkdir()
        with get('/v1/current') as f: rid=f.read(65).decode('ascii')
        if not A.HEX.fullmatch(rid): raise ValueError('Invalid release ID')
        for name,limit in [('release.json',16*1024*1024),('release.sig',16384)]:
            with get('/v1/releases/'+rid+'/'+name) as f: raw=f.read(limit+1)
            if len(raw)>limit: raise ValueError('Oversized metadata')
            (work/name).write_bytes(raw)
        if digest(work/'release.json')!=rid: raise ValueError('Release ID mismatch')
        subprocess.run(['openssl','dgst','-sha256','-verify',str(key),'-signature',str(work/'release.sig'),str(work/'release.json')],check=True)
        m=json.loads((work/'release.json').read_bytes(),object_pairs_hook=A.unique)
        if m['schemaVersion']!=2 or type(m['releaseSequence']) is not int or not 1 <= m['releaseSequence'] <= 2**63-1: raise ValueError('Unsupported release')
        seen=set()
        for r in m['files']:
            p=A.safe_path(r['path']); prefix,sep,rel=p.partition('/')
            if prefix not in ('Assets','GameData') or not sep or p.casefold() in seen or not A.HEX.fullmatch(r['sha256']) or type(r['size']) is not int or r['size']<0: raise ValueError('Invalid entry')
            seen.add(p.casefold())
        def fetch(r):
            target=stage/r['path']; target.parent.mkdir(parents=True,exist_ok=True)
            for attempt in range(3):
                try:
                    with get('/v1/blobs/'+r['sha256']) as f, target.open('wb') as out:
                        remaining=r['size']
                        while remaining:
                            b=f.read(min(remaining,1048576))
                            if not b: raise IOError('Truncated blob')
                            out.write(b); remaining-=len(b)
                        if f.read(1): raise IOError('Oversized blob')
                    if digest(target)!=r['sha256']: raise IOError('Hash mismatch')
                    print('Verified',r['path'],flush=True); return
                except (OSError,ValueError):
                    if attempt==2: raise
                    time.sleep(attempt+1)
        with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool: list(pool.map(fetch,m['files']))
        if D.verify(stage/'GameData','client')['dataVersion']!=m['dataVersion'] or A.verify(stage/'Assets')['assetVersion']!=m['assetVersion']: raise ValueError('Version mismatch')
        stage.rename(output)

if __name__=='__main__':
    p=argparse.ArgumentParser(); p.add_argument('--url',required=True); p.add_argument('--key',type=pathlib.Path,required=True); p.add_argument('--output',type=pathlib.Path,required=True); a=p.parse_args(); download(a.url,a.key.resolve(),a.output.absolute())
