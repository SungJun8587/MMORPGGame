"""Reissue an archived, signed release at a new sequence; never lower client watermark."""
import argparse, hashlib, json, pathlib, shutil, subprocess, tempfile, stat, sys
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "Data" / "Manifest"))
import manage_asset_manifest as A
import manage_game_data_manifest as D
def digest(path):
    h = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            h.update(chunk)
    return h.hexdigest()


def regular(p):
    for parent in [p, *p.parents]:
        A.check_node(parent)
    if not stat.S_ISREG(p.stat().st_mode):
        raise ValueError('Not a regular file: '+str(p))
    return p


def load(store, rid, key):
    if not A.HEX.fullmatch(rid): raise ValueError('Invalid release ID')
    folder = store/'releases'/rid
    raw = regular(folder/'release.json').read_bytes()
    sig = regular(folder/'release.sig')
    if len(raw)>16*1024*1024 or hashlib.sha256(raw).hexdigest()!=rid: raise ValueError('Invalid release bytes')
    subprocess.run(['openssl','dgst','-sha256','-verify',str(key),'-signature',str(sig),str(folder/'release.json')],check=True)
    m=json.loads(raw,object_pairs_hook=A.unique)
    if set(m)!={'schemaVersion','releaseSequence','dataVersion','assetVersion','files'} or m['schemaVersion']!=2 or type(m['releaseSequence']) is not int or not 1<=m['releaseSequence']<2**63: raise ValueError('Invalid release schema')
    return m


def reissue(archive, rid, current_store, current_id, output, public, private, sequence):
    old=load(archive,rid,public); current=load(current_store,current_id,public)
    if type(sequence) is not int or not max(old['releaseSequence'],current['releaseSequence'])<sequence<2**63: raise ValueError('Sequence must exceed both releases')
    if output.exists(): raise ValueError('Output already exists')
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        work=pathlib.Path(tmp); tree=work/'tree'; store=work/'store'; blobs=store/'blobs'; blobs.mkdir(parents=True)
        seen=set()
        for row in old['files']:
            if set(row)!={'path','size','sha256'}: raise ValueError('Invalid entry')
            rel=A.safe_path(row['path']); prefix,sep,tail=rel.partition('/')
            if prefix not in ('GameData','Assets') or not sep or not tail or rel.casefold() in seen or type(row['size']) is not int or row['size']<0 or not A.HEX.fullmatch(row['sha256']): raise ValueError('Invalid entry: '+rel)
            seen.add(rel.casefold()); src=regular(archive/'blobs'/row['sha256']); dst=tree/rel; dst.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(src,dst)
            if dst.stat().st_size!=row['size'] or digest(dst)!=row['sha256']: raise ValueError('Corrupt blob: '+rel)
            blob=blobs/row['sha256']
            if not blob.exists(): shutil.copyfile(dst,blob)
        dm=D.verify(tree/'GameData','client'); am=A.verify(tree/'Assets')
        if dm['dataVersion']!=old['dataVersion'] or am['assetVersion']!=old['assetVersion']: raise ValueError('Nested version mismatch')
        old['releaseSequence']=sequence
        raw=json.dumps(old,ensure_ascii=False,sort_keys=True,separators=(',',':')).encode('utf-8'); new_id=hashlib.sha256(raw).hexdigest()
        release=store/'releases'/new_id; release.mkdir(parents=True); (release/'release.json').write_bytes(raw)
        subprocess.run(['openssl','dgst','-sha256','-sign',str(private),'-out',str(release/'release.sig'),str(release/'release.json')],check=True)
        load(store,new_id,public)
        store.rename(output)
        return new_id

if __name__=='__main__':
    p=argparse.ArgumentParser()
    for name in ('archive','current-store','output','public','private'): p.add_argument('--'+name,type=pathlib.Path,required=True)
    for name in ('release','current-release'): p.add_argument('--'+name,required=True)
    p.add_argument('--sequence',type=int,required=True); a=p.parse_args()
    print(reissue(a.archive.absolute(),a.release,a.current_store.absolute(),a.current_release,a.output.absolute(),a.public,a.private,a.sequence))
