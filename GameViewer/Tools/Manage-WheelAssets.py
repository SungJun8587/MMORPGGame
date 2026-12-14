import argparse, hashlib, json, os, re, sys, uuid
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
PREFIX="GameViewer/Assets/Maps/Zone1/Ground/StartingVillageConcept/"
GROUPS={"WheelFrames":"AssetQuarantine","WaterwheelModel":"AssetSources"}
def safe(rel):
    p=ROOT/rel
    if p.resolve()!=p.absolute() or not p.resolve().is_relative_to(ROOT):
        raise ValueError("Unsafe path: "+str(p))
    for q in [p,*p.parents]:
        if q==ROOT: break
        if q.is_symlink() or getattr(q,"is_junction",lambda:False)():
            raise ValueError("Link: "+str(q))
    return p
def digest(p):
    with p.open("rb") as f: return hashlib.file_digest(f,"sha256").hexdigest()
def check(p,x):
    if not p.is_file() or p.stat().st_size!=x["bytes"] or digest(p)!=x["sha256"]:
        raise ValueError("Missing or changed: "+str(p))
def refs(group):
    hits=[]
    for folder in ("GameViewer","GameData","GameServer","Library","Tools"):
        for d,dirs,files in os.walk(ROOT/folder):
            dirs[:]=[v for v in dirs if v.lower() not in {"bin","obj",".git",".vs","reports","assets","__pycache__"}]
            for f in files:
                p=Path(d)/f
                if p.name in {"Manage-WheelAssets.py","WheelAssetPlan.json"}: continue
                if p.suffix.lower() not in {".cs",".py",".ps1",".bat",".json",".xml",".csproj",".props",".targets",".md",".txt",".lua",".js",".hlsl",".glsl"}: continue
                t=p.read_text(encoding="utf-8-sig",errors="replace")
                if re.search(r"(?<![\w])"+re.escape(group)+r"(?![\w])",t,re.I): hits.append(str(p.relative_to(ROOT)))
    # Asset manifests can contain folder references too.
    for p in (ROOT/"GameViewer/Assets").rglob("*"):
        if p.is_file() and p.suffix.lower() in {".json",".xml",".atlas",".txt",".gltf",".mtl"}:
            if re.search(r"(?<![\w])"+re.escape(group)+r"(?![\w])",p.read_text(encoding="utf-8-sig",errors="replace"),re.I):
                hits.append(str(p.relative_to(ROOT)))
    return sorted(set(hits))
def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("action",choices=["preview","apply","restore"])
    ap.add_argument("--group",choices=GROUPS)
    ap.add_argument("--manifest")
    ap.add_argument("--confirm",action="store_true")
    a=ap.parse_args()
    if a.action=="restore":
        if not a.manifest: ap.error("--manifest required")
        m=safe(a.manifest)
        rows=json.loads(m.read_text(encoding="utf-8"))["files"]
        pairs=[]
        for x in rows:
            src=safe(x["path"]); dst=safe(x["destination"])
            if not x["path"].startswith(PREFIX) or not x["destination"].startswith(("AssetSources/CH06J6B-","AssetQuarantine/CH06J6B-")): raise ValueError("Invalid manifest")
            if src.exists() and not dst.exists(): check(src,x); continue
            check(dst,x)
            if src.exists(): raise ValueError("Restore collision: "+str(src))
            pairs.append((dst,src))
    else:
        if not a.group: ap.error("--group required")
        rows=[x for x in json.loads(Path(__file__).with_name("WheelAssetPlan.json").read_text(encoding="utf-8")) if x["path"].startswith(PREFIX+a.group+"/")]
        hits=refs(a.group)
        print("Folder references:",*hits,sep="\n")
        print("Files:",len(rows),"Bytes:",sum(x["bytes"] for x in rows))
        for x in rows: check(safe(x["path"]),x)
        if hits:
            print("BLOCKED: inspect references before moving.")
            return 2
        if a.action=="preview": return 0
        dest=GROUPS[a.group]+"/CH06J6B-"+uuid.uuid4().hex
        pairs=[]
        for x in rows:
            x["destination"]=dest+"/files/"+x["path"]
            src=safe(x["path"]); dst=safe(x["destination"])
            if dst.exists(): raise ValueError("Destination exists")
            pairs.append((src,dst))
        m=safe(dest+"/manifest.json")
    if not a.confirm:
        print("Dry run; no changes."); return 0
    if a.action=="apply":
        m.parent.mkdir(parents=True,exist_ok=False)
        m.write_text(json.dumps({"files":rows},indent=2),encoding="utf-8")
        print("Recovery manifest:",m,flush=True)
    moved=[]
    try:
        for src,dst in pairs:
            dst.parent.mkdir(parents=True,exist_ok=True)
            if dst.exists(): raise ValueError("Destination exists")
            src.rename(dst); moved.append((src,dst))
    except Exception:
        for src,dst in reversed(moved):
            if not src.exists(): dst.rename(src)
        raise
    print("Moved:",len(moved))
    return 0
if __name__=="__main__":
    try: sys.exit(main())
    except Exception as e: print("ERROR:",e,file=sys.stderr); sys.exit(1)
