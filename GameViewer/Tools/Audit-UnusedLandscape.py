"""Landscape audit and reversible quarantine. Python 3.9+."""
import argparse, json, os, re, sys, zipfile, shutil, hashlib
from pathlib import Path
from datetime import datetime
from contextlib import ExitStack

TEXT=set(".cs .json .xml .csproj .props .targets .py .ps1 .bat .cmd .gltf .mtl .yaml .yml .csv .ini .config .xaml .js .ts .hlsl .glsl .txt .md .atlas .lua .fx .vert .frag".split())
SKIP={".git",".vs","bin","obj","__pycache__","reports","assetquarantine","node_modules"}
ROOT=Path(__file__).resolve().parents[2]
def excluded(n):
    return any(p.casefold() in SKIP for p in n.split("/"))
class Tree:
    def __init__(self,p,stack):
        self.p=p.resolve()
        if not p.exists(): raise ValueError("Path not found: "+str(p.resolve()))
        self.z=None
        if p.is_dir():
            self.files={}
            for base,dirs,files in os.walk(p,followlinks=False):
                dirs[:]=[d for d in dirs if d.casefold() not in SKIP and not (Path(base)/d).is_symlink() and not (getattr((Path(base)/d).lstat(),"st_file_attributes",0) & 1024)]
                for f in files:
                    q=Path(base)/f
                    if not q.is_symlink() and q.resolve().is_relative_to(self.p):
                        self.files[q.relative_to(p).as_posix()]=q.stat().st_size
        else:
            self.z=stack.enter_context(zipfile.ZipFile(p))
            self.files={i.filename:i.file_size for i in self.z.infolist() if not i.is_dir() and not excluded(i.filename)}
    def read(self,n):
        return self.z.read(n) if self.z else (self.p/n).read_bytes()
def audit(assets,sources):
    with ExitStack() as stack:
        a=Tree(assets,stack)
        trees=[Tree(p,stack) for p in sources]
        refs=[]
        for t in [a]+trees:
            for n in t.files:
                if not (t is not a and not t.z and (t.p/n).resolve().is_relative_to(a.p)) and Path(n).suffix.lower() in TEXT and Path(n).name not in {"Audit-UnusedLandscape.py","AssetAudit.json"}:
                    refs.append((t,n,t.read(n).decode("utf-8-sig",errors="replace")))
        out=[]
        for c in sorted(n for n in a.files if re.search(r"(?:^|/)Zone\d+/Ground/Layers\.json$",n,re.I)):
            root=c.rsplit("/",1)[0]+"/"
            active={l["Folder"].casefold() for l in json.loads(a.read(c).decode("utf-8-sig"))["Layers"]}
            for m in sorted(n for n in a.files if n.startswith(root) and n.endswith("/Landscape.json") and n[len(root):].count("/")==1):
                folder=m[len(root):].split("/")[0]; prefix=root+folder+"/"
                members=[n for n in a.files if n.startswith(prefix)]
                pattern=re.compile(r"(?<![\w-])"+re.escape(folder)+r"(?![\w-])",re.I)
                hits=[str(t.p)+":"+n for t,n,s in refs if not (t is a and n.startswith(prefix)) and pattern.search(s)]
                protected=folder.casefold() in active or bool(hits) or folder.casefold()=="startingvillageconcept"
                out.append(dict(folder=prefix,status="protected" if protected else "review_only",catalogued=folder.casefold() in active,references=sorted(set(hits)),files=len(members),bytes=sum(a.files[n] for n in members)))
        if not out: raise ValueError("No landscape catalogs/regions found in "+str(assets))
        return dict(assets=str(a.p),regions=out,limitations="Literal references only; dynamic paths and binary references require manual verification. Review candidates are not proven unused.")
def safe(root,rel):
    p=(root/rel).resolve()
    if p==root or not p.is_relative_to(root): raise ValueError("Unsafe path: "+rel)
    return p
def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("assets",type=Path,nargs="?")
    p.add_argument("sources",type=Path,nargs="*")
    p.add_argument("-o",type=Path,default=ROOT/"GameViewer/Tools/Reports/AssetAudit.json")
    p.add_argument("--quarantine",action="append",default=[],metavar="RELATIVE_FOLDER")
    p.add_argument("--restore",type=Path,metavar="BACKUP_DIRECTORY")
    p.add_argument("--confirm",action="store_true")
    args=p.parse_args()
    assets=(args.assets or ROOT/"GameViewer/Assets").resolve()
    backuproot=ROOT/"AssetQuarantine"
    if backuproot.exists() and backuproot.resolve()!=backuproot: raise ValueError("Backup root must not be redirected")
    if args.restore:
        b=args.restore.resolve()
        if not b.is_relative_to(backuproot.resolve()) or b==backuproot.resolve(): raise ValueError("Restore must use a backup under "+str(backuproot))
        manifest=json.loads((b/"manifest.json").read_text(encoding="utf-8"))
        if Path(manifest["assets"]).resolve()!=assets: raise ValueError("Asset root mismatch")
        pairs=[(safe(b/"files",r),safe(assets,r)) for r in manifest["folders"]]
        for s,d in pairs:
            if not s.is_dir() or d.exists(): raise ValueError("Restore conflict or missing backup: "+str(d))
        if not args.confirm: print("Restore preview:",pairs); return
        for s,d in pairs: d.parent.mkdir(parents=True,exist_ok=True); s.rename(d)
        print("Restored:",len(pairs)); return
    sources=args.sources or ([ROOT/"GameViewer",ROOT/"GameData"]+[ROOT/n for n in ("GameServer","Library","Tools") if (ROOT/n).is_dir()])
    result=audit(assets,sources)
    args.o.parent.mkdir(parents=True,exist_ok=True)
    args.o.write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding="utf-8")
    candidates={r["folder"].rstrip("/"):r for r in result["regions"] if r["status"]=="review_only"}
    for k,r in candidates.items(): print(f'{k}: {r["files"]} files, {r["bytes"]/1048576:.2f} MiB')
    print("Review candidates:",len(candidates),"Report:",args.o)
    if not args.quarantine: return
    if not assets.is_dir(): raise ValueError("Quarantine requires a directory")
    selected=list(dict.fromkeys(x.replace("\\","/").rstrip("/") for x in args.quarantine))
    if len(selected)!=1: raise ValueError("Select one folder per quarantine operation")
    for r in selected:
        if r not in candidates: raise ValueError("Not a current review candidate: "+r)
        if not safe(assets,r).is_dir(): raise ValueError("Missing directory: "+r)
    if not args.confirm: print("Quarantine preview:",selected); return
    b=backuproot/datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    b.mkdir(parents=True)
    (b/"manifest.json").write_text(json.dumps({"assets":str(assets),"folders":selected},indent=2),encoding="utf-8")
    for r in selected:
        d=safe(b/"files",r); d.parent.mkdir(parents=True,exist_ok=True)
        safe(assets,r).rename(d)
    print("Quarantined. Backup:",b)
if __name__=="__main__":
    try: main()
    except (OSError,ValueError,KeyError,zipfile.BadZipFile) as e:
        print("ERROR:",e,file=sys.stderr); sys.exit(1)
