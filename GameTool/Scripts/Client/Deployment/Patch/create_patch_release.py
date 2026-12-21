"""DS06B: build signed immutable releases from reviewed public data and published assets."""
import argparse, hashlib, json, pathlib, shutil, subprocess, tempfile, os, sys
# GT53: manifest modules reside in Data/Manifest after migration.
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "Data" / "Manifest"))
import manage_asset_manifest as A
import manage_game_data_manifest as D


def digest(p):
    with p.open('rb') as f:
        h = hashlib.sha256()
        for b in iter(lambda: f.read(1048576), b''): h.update(b)
    return h.hexdigest()


def build(source, assets, output, key, sequence):
    if type(sequence) is not int or not 1 <= sequence <= 2**63-1: raise ValueError("Invalid release sequence")
    if output.exists(): raise ValueError('Output must not exist')
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        work = pathlib.Path(tmp)
        public = work/'public'
        subprocess.run([os.sys.executable, str(pathlib.Path(__file__).resolve().parents[2] / 'Data' / 'Export' / 'Export-ClientData.py'), '--source', str(source), '--output', str(public)], check=True)
        dm = D.verify(public, 'client'); am = A.verify(assets)
        store = work/'store'; blobs = store/'blobs'; blobs.mkdir(parents=True)
        entries = []
        for base, manifest, name, prefix in [(public,dm,D.NAME,'GameData'),(assets,am,A.NAME,'Assets')]:
            for row in manifest['files'] + [{'path':name,'size':(base/name).stat().st_size,'sha256':digest(base/name)}]:
                rel = A.safe_path(row['path']); src = base/rel; target = blobs/row['sha256']
                if not target.exists(): shutil.copyfile(src,target)
                if target.stat().st_size != row['size'] or digest(target)!=row['sha256']: raise ValueError('Changed file: '+rel)
                entries.append(dict(row,path=prefix+'/'+rel))
        payload = dict(schemaVersion=2,releaseSequence=sequence,dataVersion=dm['dataVersion'],assetVersion=am['assetVersion'],files=sorted(entries,key=lambda r:r['path']))
        raw = json.dumps(payload,ensure_ascii=False,sort_keys=True,separators=(',',':')).encode('utf-8')
        rid = hashlib.sha256(raw).hexdigest(); release = store/'releases'/rid; release.mkdir(parents=True)
        (release/'release.json').write_bytes(raw)
        subprocess.run(['openssl','dgst','-sha256','-sign',str(key),'-out',str(release/'release.sig'),str(release/'release.json')],check=True)
        store.rename(output)
        return rid

if __name__=='__main__':
    p=argparse.ArgumentParser()
    for name in ('source','assets','output','key'): p.add_argument('--'+name,type=pathlib.Path,required=True)
    p.add_argument("--sequence",type=int,required=True)
    a=p.parse_args(); print(build(a.source.resolve(),a.assets.resolve(),a.output.absolute(),a.key.resolve(),a.sequence))
