# Synthetic spatial index test; not a ZoneServer benchmark.
import random, time
from collections import defaultdict

def bounds(a,b):
    return tuple(int(v//8) for v in (min(a[0],b[0])-1.25,min(a[1],b[1])-1.25,max(a[0],b[0])+1.25,max(a[1],b[1])+1.25))
def cells(b):
    return {(x,y) for x in range(b[0],b[2]+1) for y in range(b[1],b[3]+1)}
def run(n):
    rng=random.Random(42); grid=defaultdict(set); old={}; wide=set(); changes=0; start=time.perf_counter()
    pos=[(rng.uniform(0,500),rng.uniform(0,500)) for _ in range(n)]
    goals=[(x+rng.uniform(-20,20),y+rng.uniform(-20,20)) for x,y in pos]; goals[0]=(5000,5000)
    for tick in range(100):
        for i,(x,y) in enumerate(pos):
            g=goals[i]; pos[i]=(x+(g[0]-x)*.02,y+(g[1]-y)*.02)
            b=bounds(pos[i],g)
            if old.get(i)==b: continue
            if i in old:
                if i in wide: wide.remove(i)
                else:
                    for c in cells(old[i]):
                        grid[c].remove(i)
                        if not grid[c]: del grid[c]
            old[i]=b; changes+=1
            if (b[2]-b[0]+1)*(b[3]-b[1]+1)>256: wide.add(i)
            else:
                for c in cells(b): grid[c].add(i)
        ref=defaultdict(set); rw=set()
        for i in range(n):
            b=bounds(pos[i],goals[i])
            if (b[2]-b[0]+1)*(b[3]-b[1]+1)>256: rw.add(i)
            else:
                for c in cells(b): ref[c].add(i)
        assert grid==ref and wide==rw
    print(f'{n}: 100 ticks, {changes} changed bounds / {n*100} full rebuild entries, {time.perf_counter()-start:.3f}s, PASS')
if __name__=='__main__':
    for n in (100,500,1000): run(n)
