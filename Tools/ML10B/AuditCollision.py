import argparse, collections, json, math, hashlib, pathlib, struct
import openpyxl

def f32(x): return struct.unpack('<f',struct.pack('<f',x))[0]
def read(p): return json.loads(p.read_text(encoding='utf-8-sig'))['Block']
def key(r): return tuple(r[k] for k in ('ZoneId','Type','X','Y','W','H','R'))
def raster(rows, bounds, client):
    a,b,c,d=bounds; nx=math.ceil(c-a); ny=math.ceil(d-b)
    if nx<=0 or ny<=0 or nx*ny> 64*1024*1024: raise ValueError('Invalid bounds')
    cells=bytearray(nx*ny)
    def ix(v): return max(0,min(nx-1,math.floor(v-a)))
    def iy(v): return max(0,min(ny-1,math.floor(v-b)))
    for row in rows:
        _,t,x,y,w,h,r=key(row)
        if client: x,y,w,h,r=map(f32,(x,y,w,h,r))
        if t=='Rect':
            x,y,w,h=map(f32,(x-.5,y-.5,w+1,h+1)); X=x+w; Y=y+h
            if X<=a or Y<=b or x>=c or y>=d: continue
            for j in range(iy(y),max(iy(y),iy(Y-1e-6))+1):
                for i in range(ix(x),max(ix(x),ix(X-1e-6))+1): cells[j*nx+i]=1
        elif t=='Circle':
            x,y,r=map(f32,(x,y,r+.5))
            if x+r<=a or y+r<=b or x-r>=c or y-r>=d: continue
            for j in range(iy(y-r),iy(y+r)+1):
                for i in range(ix(x-r),ix(x+r)+1):
                    dx=max(a+i-x,0,x-(a+i+1)); dy=max(b+j-y,0,y-(b+j+1))
                    if dx*dx+dy*dy<=r*r: cells[j*nx+i]=1
        else: raise ValueError('Unknown shape: '+str(t))
    return cells,nx

def main():
    p=argparse.ArgumentParser(); p.add_argument('--root',type=pathlib.Path,default=pathlib.Path('.')); p.add_argument('--server',type=pathlib.Path); p.add_argument('--client',type=pathlib.Path); p.add_argument('--terrain',type=int,default=1); p.add_argument('--bounds',type=float,nargs=4,default=[0,0,500,500]); p.add_argument('--point',type=float,nargs=2,default=[349,231]); args=p.parse_args()
    base=args.root/'GameData'; sp=args.server or base/'Block.json'; cp=args.client or base/'Block.json'; s=read(sp); c=read(cp)
    wb=openpyxl.load_workbook(base/'World.xlsx',read_only=True,data_only=True); it=iter(wb['Block'].values); headers=[v.split(':')[0] for v in next(it) if v]; excel=[dict(zip(headers,r)) for r in it if r[0] is not None]; wb.close()
    for name,rows in [('Excel',excel),('Server',s),('Client',c)]:
        for row in rows:
            z,t,x,y,w,h,r=key(row)
            if not all(math.isfinite(v) for v in (x,y,w,h,r)) or not ((t=='Rect' and w>0 and h>0) or (t=='Circle' and r>0)): raise ValueError(f'{name}: invalid row {row}')
        print(name,len(rows),'duplicates',len(rows)-len(set(map(key,rows))))
    for name,left,right in [('Excel/server',excel,s),('Server/client',s,c)]:
        l=collections.Counter(map(key,left)); r=collections.Counter(map(key,right)); print(name,'left-only',sum((l-r).values()),'right-only',sum((r-l).values()))
    for path in (sp,cp): print(path,hashlib.sha256(path.read_bytes()).hexdigest())
    S,n=raster([r for r in s if r['ZoneId']==args.terrain],args.bounds,False); C,_=raster([r for r in c if r['ZoneId']==args.terrain],args.bounds,True)
    diff=[i for i,(x,y) in enumerate(zip(S,C)) if x!=y]; print('blocked server/client',sum(S),sum(C),'different cells',len(diff)); print('first differences',[(args.bounds[0]+i%n,args.bounds[1]+i//n,S[i],C[i]) for i in diff[:30]])
    x,y=args.point; a,b,c,d=args.bounds
    if a<=x<c and b<=y<d:
        i=math.floor(y-b)*n+math.floor(x-a); print('point',args.point,'server/client blocked',S[i],C[i])
if __name__=='__main__': main()
