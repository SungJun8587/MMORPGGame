# -*- coding: utf-8 -*-
"""Run with Python 3 and openpyxl; dry run by default."""
import argparse, json, hashlib, math, shutil, tempfile
from pathlib import Path
from datetime import datetime
import openpyxl
ROWS = [(1, 6, 5, 170, 400, 5, 5, 7, 2, 1000), (1, 29, 1, 200, 370, 5, 6, 8, 3, 1000), (1, 11, 1, 330, 420, 5, 8, 9, 4, 1000), (1, 101, 1, 440, 350, 5, 10, 10, 5, 1000)]
KEYS = ['ZoneId', 'MonsterId', 'Count', 'X', 'Y', 'Radius', 'MinLevel', 'MaxLevel', 'Grade', 'GradeChancePermille']
def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("root", type=Path)
    ap.add_argument("--apply", action="store_true")
    args=ap.parse_args()
    d=args.root/"GameData"
    paths=[d/n for n in ("World.xlsx","Spawn.json","Manifest.json")]
    w=openpyxl.load_workbook(paths[0])
    ws=w["Spawn"]
    if [str(c.value).split(":")[0] for c in ws[1]][:10]!=KEYS:
        raise SystemExit("Unexpected Spawn schema")
    data=json.loads(paths[1].read_text(encoding="utf-8-sig"))
    manifest=json.loads(paths[2].read_text(encoding="utf-8-sig"))
    old=data["Spawn"]
    excel=[tuple(r[:10]) for r in ws.iter_rows(min_row=2,values_only=True) if r[0] is not None]
    if sorted(excel)!=sorted(tuple(r[k] for k in KEYS) for r in old):
        raise SystemExit("Excel/JSON mismatch; synchronize first")
    stats={(r["MonsterId"],r["Level"]) for r in json.loads((d/"MonsterStat.json").read_text(encoding="utf-8-sig"))["MonsterStat"]}
    blocks=json.loads((d/"Block.json").read_text(encoding="utf-8-sig"))["Block"]
    npcs=json.loads((d/"Npc.json").read_text(encoding="utf-8-sig"))["Npc"]
    import base64, struct
    m=json.loads((d/"Maps/zone1.map.json").read_text(encoding="utf-8-sig"))
    if (m["Width"],m["Height"],m["TileSize"])!=(250,250,2):
        raise SystemExit("Map dimensions changed; review coordinates")
    blocked=base64.b64decode(m["Blocked"])
    tiles=struct.unpack("<62500H",base64.b64decode(m["Tiles"]))
    added=0
    for row in ROWS:
        zone,mid,count,x,y,r,lo,hi,grade,chance=row
        if row in excel: continue
        if any((mid,l) not in stats for l in range(lo,hi+1)):
            raise SystemExit("Missing monster stats")
        for yy in range(y-r-2,y+r+3,2):
            for xx in range(x-r-2,x+r+3,2):
                if math.hypot(xx-x,yy-y)<=r+2 and (blocked[yy//2*250+xx//2] or tiles[yy//2*250+xx//2] not in (1,2,3,8)):
                    raise SystemExit(f"Blocked terrain: {x},{y}")
        if any(b["ZoneId"]==zone and math.hypot(x-b["X"],y-b["Y"])<r+max(b["R"],b["W"],b["H"])+2 for b in blocks):
            raise SystemExit(f"Block overlap: {x},{y}")
        if any(n["ZoneId"]==zone and math.hypot(x-n["X"],y-n["Y"])<=r+45 for n in npcs):
            raise SystemExit(f"NPC proximity: {x},{y}")
        if any(n["ZoneId"]==zone and math.hypot(x-n["X"],y-n["Y"])<=r+n["Radius"]+20 for n in old):
            raise SystemExit(f"Spawn overlap: {x},{y}")
        old.append(dict(zip(KEYS,row)))
        ws.append(row)
        added+=1
    print(f"New groups: {added}; total Zone1 monsters: {sum(r['Count'] for r in old if r['ZoneId']==1)}")
    if not args.apply or not added: return
    with tempfile.TemporaryDirectory(dir=d) as tmp:
        t=Path(tmp)
        w.save(t/"World.xlsx")
        (t/"Spawn.json").write_text(json.dumps(data,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")
        entries=[e for e in manifest["files"] if e["path"]=="Spawn.json"]
        if len(entries)!=1: raise SystemExit("Manifest Spawn entry missing or duplicated")
        raw=(t/"Spawn.json").read_bytes()
        entries[0].update(size=len(raw),sha256=hashlib.sha256(raw).hexdigest())
        (t/"Manifest.json").write_text(json.dumps(manifest,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")
        backup=d/("ML06D_backup_"+datetime.now().strftime("%Y%m%d_%H%M%S_%f"))
        backup.mkdir()
        for path in paths: shutil.copy2(path,backup/path.name)
        try:
            for path in paths: (t/path.name).replace(path)
        except Exception:
            for path in paths: shutil.copy2(backup/path.name,path)
            raise
        print("Backup:",backup)
if __name__=="__main__": main()
