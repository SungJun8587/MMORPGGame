"""Read-only tile usage audit. Python 3.9+."""
import argparse, base64, collections, json, struct
from pathlib import Path

def load(p):
    return json.loads(p.read_text(encoding="utf-8-sig"))

def audit(root):
    maps=[]; errors=[]; used=set(); defined=set()
    for base in (root/"GameData", root/"GameViewer"/"Assets"):
        if not base.is_dir():
            errors.append("Missing directory: "+str(base))
            continue
        for p in sorted(base.rglob("*.map.json")):
            try:
                m=load(p)
                w,h=m["Width"],m["Height"]
                if type(w)!=int or type(h)!=int or min(w,h)<=0:
                    raise ValueError("Invalid dimensions")
                raw=base64.b64decode(m["Tiles"],validate=True)
                if len(raw)!=w*h*2: raise ValueError("Tile byte length mismatch")
                counts=collections.Counter(x[0] for x in struct.iter_unpack("<H",raw))
                defs={}
                for t in m["TileDefs"]:
                    i,s=t["Id"],t["Sprite"]
                    if type(i)!=int or not 0<=i<=65535 or i in defs or not isinstance(s,str):
                        raise ValueError("Invalid or duplicate tile definition")
                    defs[i]=s
                rows=[{"id":i,"sprite":s,"cells":counts[i]} for i,s in sorted(defs.items())]
                unknown=sorted(set(counts)-set(defs))
                maps.append({"path":str(p.relative_to(root)),"zone":m.get("ZoneId"),"cells":w*h,"tiles":rows,"undefined_ids":unknown})
                defined.update(defs.values()); used.update(s for i,s in defs.items() if counts[i])
                if unknown: errors.append(str(p)+": undefined IDs "+str(unknown))
            except Exception as e: errors.append(str(p)+": "+str(e))
    atlas=root/"GameViewer"/"Assets"/"Maps"/"Atlas.json"
    sprites={}; pages=[]
    try:
        a=load(atlas); sprites=a["Sprites"]
        if not isinstance(sprites,dict): raise ValueError("Invalid Sprites")
        pages=[a["Image"]]+a.get("AdditionalImages",[])
        for name in pages:
            if not (atlas.parent/name).is_file(): errors.append("Missing atlas page: "+name)
        for name,r in sprites.items():
            if not 0<=r.get("Page",0)<len(pages): errors.append("Invalid atlas page index: "+name)
    except Exception as e: errors.append(str(atlas)+": "+str(e))
    if not maps: errors.append("No maps parsed")
    # All tile definitions are retained, even when no current cell uses them.
    # Search exact logical keys in text sources; no absence claim for binary data.
    candidates={s for s in sprites if s.startswith("tile_")}|defined
    refs=collections.defaultdict(list)
    import re
    pattern=re.compile(r"(?<![A-Za-z0-9_])tile_[A-Za-z0-9_]+")
    for folder in ("GameViewer","GameData","GameServer","Library","GameTool"):
        for p in (root/folder).rglob("*"):
            if not p.is_file() or p==atlas or p.name.endswith(".map.json"): continue
            rel=p.relative_to(root)
            if any(x.lower() in {"bin","obj",".git",".vs","reports","__pycache__"} for x in rel.parts): continue
            if p.suffix.lower() not in {".cs",".json",".py",".xml",".props",".csproj",".txt",".md",".bat",".ps1"}: continue
            try:
                for key in set(pattern.findall(p.read_text(encoding="utf-8-sig")))&candidates:
                    refs[key].append(rel.as_posix())
            except (OSError,UnicodeError) as e: errors.append(str(rel)+": "+str(e))
    rows=[]
    for s in sorted(candidates):
        status="used_cells" if s in used else "defined_editor_keep" if s in defined else "text_reference_keep" if refs[s] else "review_only"
        rows.append({"sprite":s,"status":status,"in_atlas":s in sprites,"references":sorted(refs[s])})
    return {"maps":maps,"atlas_pages":pages,"sprites":rows,"missing_defined_sprites":sorted(defined-set(sprites)),"errors":errors,"limitations":"Read only. No binary/XLSX or dynamic key resolution; no atlas repacking or deletion. Zero cells is not unused."}

def main():
    p=argparse.ArgumentParser()
    p.add_argument("--root",type=Path,default=Path(__file__).resolve().parents[5])
    p.add_argument("-o","--output",type=Path)
    args=p.parse_args()
    root=args.root.resolve()
    report=audit(root)
    out=args.output or root/"GameTool"/"Reports"/"Client"/"Assets"/"TileAssetAudit.json"
    out.parent.mkdir(parents=True,exist_ok=True)
    out.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding="utf-8")
    print(out)
    print("Maps:",len(report["maps"]),"Errors:",len(report["errors"]))
    return int(bool(report["errors"] or report["missing_defined_sprites"]))
if __name__=="__main__":
    raise SystemExit(main())
