import argparse, csv, json, math
from pathlib import Path

def audit(rows):
    for i,c in enumerate(rows):
        if c['Type'] != 'Circle': continue
        for j,r in enumerate(rows):
            if r['Type'] != 'Rect' or r['ZoneId'] != c['ZoneId']: continue
            x,y,rad=c['X'],c['Y'],c['R']
            if r['X'] <= x-rad and x+rad <= r['X']+r['W'] and r['Y'] <= y-rad and y+rad <= r['Y']+r['H']:
                yield [i+1,j+1,c['ZoneId'],x,y,rad,r['X'],r['Y'],r['W'],r['H']]

def main():
    p=argparse.ArgumentParser(description='Read-only collision containment review; no automatic deletion.')
    p.add_argument('--block',type=Path,default=Path('GameData/Block.json'))
    p.add_argument('--out',type=Path,default=Path('ML10C4_Review.csv'))
    a=p.parse_args(); rows=json.loads(a.block.read_text(encoding='utf-8-sig'))['Block']
    result=list(audit(rows))
    with a.out.open('w',encoding='utf-8-sig',newline='') as f:
        w=csv.writer(f); w.writerow(['CircleRow','RectRow','ZoneId','CircleX','CircleY','Radius','RectX','RectY','Width','Height']); w.writerows(result)
    print(f'{len(rows)} blocks; {len(result)} containment pairs; review only: {a.out}')
if __name__=='__main__': main()
