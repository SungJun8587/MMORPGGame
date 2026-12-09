import json,zipfile,base64,struct,math,collections,numpy as np
from pathlib import Path
import sys
root=Path(sys.argv[1]) if len(sys.argv)>1 else Path(__file__).resolve().parents[1]
m=json.loads((root/'Game/GameData/Maps/zone1.map.json').read_text(encoding='utf-8-sig')); b=json.loads((root/'Game/GameData/Block.json').read_text(encoding='utf-8-sig'))['Block']
g=np.zeros((500,500),bool)
for a in b:
 if a['ZoneId']!=1:continue
 x,y=a['X'],a['Y']; r=a['R']+.5
 if a['Type']=='Circle':
  for j in range(max(0,math.floor(y-r)),min(499,math.floor(y+r))+1):
   for i in range(max(0,math.floor(x-r)),min(499,math.floor(x+r))+1):
    if (max(i-x,0,x-i-1)**2+max(j-y,0,y-j-1)**2)<r*r:g[j,i]=1
 else:g[max(0,math.floor(y-.5)):min(500,math.ceil(y+a['H']+.5)),max(0,math.floor(x-.5)):min(500,math.ceil(x+a['W']+.5))]=1
seen=np.zeros_like(g); q=collections.deque([(240,250)]); assert not g[250,240];seen[250,240]=1
while q:
 x,y=q.popleft()
 for i,j in ((x+1,y),(x-1,y),(x,y+1),(x,y-1)):
  if 0<=i<500 and 0<=j<500 and not g[j,i] and not seen[j,i]:seen[j,i]=1;q.append((i,j))
t=np.frombuffer(base64.b64decode(m['Tiles']),dtype='<u2').reshape(250,250); w=(t[38:70,179:211]==6); water=np.repeat(np.repeat(w,2,0),2,1); print('water',w.sum(),'unblocked',np.sum(water & ~g[76:140,358:422]));
lines=[]
for name,arr in [('N',g[84:94,386:394]),('S',g[122:132,386:394]),('W',g[104:112,366:376].T),('E',g[104:112,404:414].T)]:
 free=np.where(~arr.any(axis=0))[0].tolist(); lines.append(f'{name}: straight free lanes {free}, width {len(free)}');print(lines[-1])
for s in m['Spawns']:
 x,y,r=map(int,(s['X'],s['Y'],s['Radius'])); pts=[(i,j) for j in range(max(0,y-r),min(500,y+r+1)) for i in range(max(0,x-r),min(500,x+r+1)) if (i-x)**2+(j-y)**2<=r*r]; free=sum(not g[j,i] for i,j in pts); reachable=sum(seen[j,i] for i,j in pts);lines.append(f'Spawn {x},{y}: reachable {reachable}/{free} free samples')
for x,y in [(390,104),(390,118),(381,147),(390,89),(390,127),(371,108),(409,108)]:lines.append(f'Point {x},{y}: reachable={bool(seen[y,x])}')
lines.insert(0,f'Water tiles={w.sum()}, unblocked water cells={np.sum(water & ~g[76:140,358:422])}')
print('\n'.join(lines))
assert np.sum(water & ~g[76:140,358:422]) == 0
assert all(seen[y,x] for x,y in [(390,104),(390,118),(381,147),(390,89),(390,127),(371,108),(409,108)])
