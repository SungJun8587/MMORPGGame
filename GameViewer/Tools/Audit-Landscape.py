"""Read-only audit of GameData and GameViewer landscape ZIPs (Python 3)."""
import argparse, collections, json, re, struct, zipfile
from pathlib import Path

def audit(data, viewer):
    def load(z,n): return json.loads(z.read(n).decode("utf-8-sig"))
    def size(z,n):
        with z.open(n) as f: h=f.read(24)
        if len(h)!=24 or h[:8]!=b'\x89PNG\r\n\x1a\n' or h[12:16]!=b'IHDR':
            raise ValueError("invalid PNG header: "+n)
        return struct.unpack(">II",h[16:24])
    names=set(viewer.namelist())
    dn=set(data.namelist())
    result={"tables":{}, "zones":[], "issues":[]}
    for table in ("ZoneRule","ZoneLink","Spawn","Block","Npc"):
        rows=load(data,"GameData/"+table+".json")[table]
        result["tables"][table]={"rows":len(rows),"by_zone":dict(collections.Counter(str(r.get("ZoneId","unspecified")) for r in rows))}
    ids={int(m.group(1)) for n in dn if (m:=re.fullmatch(r"GameData/Maps/zone(\d+)\.map\.json",n))}
    ids.update(int(k) for k in result["tables"]["ZoneRule"]["by_zone"] if k.isdigit())
    ids.update(int(m.group(1)) for n in names if (m:=re.match(r"Assets/Maps/Zone(\d+)/",n)))
    for zid in sorted(ids):
        root=f"Assets/Maps/Zone{zid}/Ground/"
        mp=f"GameData/Maps/zone{zid}.map.json"
        m=load(data,mp) if mp in dn else {}
        w=m.get("Width",0)*m.get("TileSize",0); h=m.get("Height",0)*m.get("TileSize",0)
        zone={"id":zid,"world":[w,h],"layers":[],"uncatalogued_manifests":[]}
        result["zones"].append(zone)
        if not m: result["issues"].append(f"Zone{zid}: missing map")
        if root+"Layers.json" not in names:
            result["issues"].append(f"Zone{zid}: no explicit catalog"); continue
        layers=load(viewer,root+"Layers.json")["Layers"]
        used=set()
        for layer in layers:
            folder=layer["Folder"]; base=root+(folder+"/" if folder else "")
            used.add(base+"Landscape.json")
            if base+"Landscape.json" not in names:
                result["issues"].append(base+" missing manifest"); continue
            r=load(viewer,base+"Landscape.json")
            x,y,rw,rh,p=(r[k] for k in ("X","Y","Width","Height","PixelsPerUnit"))
            if min(x,y)<0 or min(rw,rh)<1 or x+rw>w or y+rh>h or p not in (4,8,16):
                result["issues"].append(base+" invalid region"); continue
            cols=(rw*p+1023)//1024; rows=(rh*p+1023)//1024
            empty=set(r.get("EmptyChunks",[]))
            if any(i<0 or i>=cols*rows for i in empty): result["issues"].append(base+" invalid empty index")
            info={"folder":folder,"kind":layer["Kind"],"bounds":[x,y,rw,rh],"ppu":p,"expected":cols*rows-len(empty),"full":0,"lod":0,"full_rgba_bytes":0}
            zone["layers"].append(info)
            for i in range(cols*rows):
                if i in empty: continue
                row,col=divmod(i,cols); filename=f"{row:03}_{col:03}.png"
                expected=(min(1024,rw*p-col*1024),min(1024,rh*p-row*1024))
                for kind,path in (("full",base+filename),("lod",base+"LOD/"+filename)):
                    if path not in names:
                        if kind=="full": result["issues"].append(path+" missing")
                        continue
                    try: actual=size(viewer,path)
                    except ValueError as e: result["issues"].append(str(e)); continue
                    info[kind]+=1
                    if kind=="full":
                        info["full_rgba_bytes"]+=actual[0]*actual[1]*4
                        if actual!=expected: result["issues"].append(path+" wrong dimensions")
        zone["uncatalogued_manifests"]=sorted(n for n in names if n.startswith(root) and n.endswith("/Landscape.json") and n not in used)
    return result

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("data"); p.add_argument("viewer"); p.add_argument("-o","--output",default="LandscapeAudit.json")
    a=p.parse_args()
    with zipfile.ZipFile(a.data) as d, zipfile.ZipFile(a.viewer) as v: report=audit(d,v)
    Path(a.output).write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding="utf-8")
    print(f"{len(report['zones'])} zones, {len(report['issues'])} issues: {a.output}")
if __name__=="__main__": main()
