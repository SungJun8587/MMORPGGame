"""Audit legacy landscape catalogs; never modifies assets."""
import importlib.util
import json
from pathlib import Path
from contextlib import ExitStack
import argparse
import re
import sys

ROOT=Path(__file__).resolve().parents[5]
def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--root",type=Path,default=ROOT)
    p.add_argument("-o","--output",type=Path)
    args=p.parse_args()
    root=args.root.resolve()
    assets=root/"GameViewer/Assets"
    spec=importlib.util.spec_from_file_location("asset_audit",Path(__file__).with_name("Audit-UnusedLandscape.py"))
    mod=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    sources=[root/n for n in ("GameViewer","GameData","GameServer","Library","GameTool") if (root/n).is_dir()]
    if not (root/"GameData").is_dir(): raise ValueError("GameData missing")
    with ExitStack() as stack:
        a=mod.Tree(assets,stack)
        trees=[a]+[mod.Tree(s,stack) for s in sources]
        refs=[]
        for t in trees:
            for n in t.files:
                if t is not a and (t.p/n).resolve().is_relative_to(assets): continue
                if Path(n).name in ("Audit-LegacyCatalogs.py","Audit-UnusedLandscape.py"): continue
                if Path(n).suffix.lower() in mod.TEXT:
                    refs.append((t,n,t.read(n).decode("utf-8-sig",errors="replace")))
        rows=[]
        for n in sorted(a.files):
            if not re.search(r"(?:^|/)Zone\d+/Ground/Layers[.-].+\.json$",n,re.I): continue
            active=n.rsplit("/",1)[0]+"/Layers.json"
            if active not in a.files: continue
            def folders(k):
                return {x["Folder"] for x in json.loads(a.read(k).decode("utf-8-sig"))["Layers"]}
            old=folders(n)
            current={x.casefold() for x in folders(active)}
            hits=[str(t.p)+":"+k for t,k,s in refs if not (t is a and k==n) and Path(n).name.casefold() in s.casefold()]
            patterns=[str(t.p)+":"+k for t,k,s in refs if Path(k).suffix.lower() in {".cs",".py",".ps1",".bat",".csproj",".targets"} and re.search(r"Layers(?:\*|[.]\*)|(?:EnumerateFiles|GetFiles|glob|rglob)\s*\([^;\n]*Layers",s,re.I)]
            legacy=[]
            for f in sorted(old):
                if f.casefold() in current: continue
                prefix=n.rsplit("/",1)[0]+"/"+f+"/"
                members=[k for k in a.files if k.startswith(prefix)]
                pat=re.compile(r"(?<![\w-])"+re.escape(f)+r"(?![\w-])",re.I)
                other=[str(t.p)+":"+k for t,k,s in refs if not (t is a and (k==n or k.startswith(prefix))) and pat.search(s)]
                legacy.append(dict(folder=prefix,files=len(members),bytes=sum(a.files[k] for k in members),other_references=sorted(set(other)),status="protected" if other or f.casefold()=="startingvillageconcept" else "review_only"))
            rows.append(dict(catalog=n,bytes=a.files[n],references=sorted(set(hits)),wildcard_review=sorted(set(patterns)),legacy_only_regions=legacy))
    out=args.output or root/"GameTool/Reports/Client/Assets/LegacyCatalogAudit.json"
    out.parent.mkdir(parents=True,exist_ok=True)
    out.write_text(json.dumps(dict(catalogs=rows,limitations="Literal and selected wildcard checks only; no files moved or deleted."),ensure_ascii=False,indent=2),encoding="utf-8")
    print("Catalogs:",len(rows),"Report:",out)
if __name__=="__main__":
    try: main()
    except (OSError,ValueError,KeyError) as e:
        print("ERROR:",e,file=sys.stderr); sys.exit(1)
