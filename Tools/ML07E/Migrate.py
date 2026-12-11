import argparse, pathlib, shutil, datetime, tempfile, os, math
from openpyxl import load_workbook
P=argparse.ArgumentParser(); P.add_argument('--root',required=True,type=pathlib.Path); P.add_argument('--apply',action='store_true'); a=P.parse_args()
base=a.root.resolve()/'GameData'; ref=pathlib.Path(__file__).resolve().parent/'Reference'; names=['Monster','Hero','Equip','World']; books={n:load_workbook(base/(n+'.xlsx')) for n in names}; refs={n:load_workbook(ref/(n+'.xlsx')) for n in names}
def headers(s):
 d={}
 for c in s[1]:
  if c.value is None: continue
  k=str(c.value).split(':')[0]
  if k in d: raise ValueError(f'{s.title}: duplicate {k}')
  d[k]=c.column
 return d
def rows(s):
 return [r for r in range(2,s.max_row+1) if s.cell(r,1).value is not None and not str(s.cell(r,1).value).startswith('#')]
def merge(n,t,fields,keys,defaults):
 s=books[n][t]; q=refs[n][t]; h=headers(s); j=headers(q); lookup={}
 for r in rows(q):
  k=tuple(q.cell(r,j[x]).value for x in keys)
  if k in lookup: raise ValueError(f'{t}: duplicate reference key {k}')
  lookup[k]=r
 for f in fields:
  if f in h:
   if s.cell(1,h[f]).value != q.cell(1,j[f]).value: raise ValueError(f'{t}: incompatible existing header {f}')
   continue
  col=s.max_column+1; s.cell(1,col,q.cell(1,j[f]).value)
  for r in rows(s):
   k=tuple(s.cell(r,h[x]).value for x in keys); rr=lookup.get(k)
   v=q.cell(rr,j[f]).value if rr else defaults[f]
   if v is None: raise ValueError(f'{t}: missing {f} for {k}')
   s.cell(r,col,v)
  print(f'{t}: added {f}')
stats='AccuracyBonus Evasion CriticalChance CriticalResistance CriticalBonus ArmorPenetration DamageReduction LevelPenaltyPerLevel'.split()
for n,t,k in [('Hero','Hero',['Id']),('Hero','Level',['Level']),('Equip','Equip',['Slot','Tier'])]: merge(n,t,stats,k,dict.fromkeys(stats,0))
merge('Monster','Monster',['Level'],['Id'],{'Level':None})
merge('Monster','DropGroup',['MinLevel','MaxLevel'],['GroupId','Kind','RefId','Tier','ChancePermille','MinCount','MaxCount','Rolls'],{'MinLevel':1,'MaxLevel':100})
for t in ['MonsterStat','MonsterGrade']:
 if t not in books['Monster'].sheetnames:
  s=books['Monster'].create_sheet(t)
  for row in refs['Monster'][t].values: s.append(row)
  print('added sheet',t)
 s=books['Monster'][t]; h=headers(s); expected=headers(refs['Monster'][t]); missing=set(expected)-set(h)
 if missing: raise ValueError(f'{t}: missing existing columns {missing}; manual merge required')
 if t=='MonsterStat':
  for f in ['AttackRange','Speed']:
   c=s.cell(1,h[f]); allowed=[f+':float',f+':double[0.01..100]']
   if c.value not in allowed: raise ValueError(f'Unexpected header {c.value}')
   c.value=f+':float'
   for r in rows(s):
    v=s.cell(r,h[f]).value
    if not isinstance(v,(int,float)) or not math.isfinite(v) or not .01<=v<=100: raise ValueError(f'{t} {f} row {r}: invalid {v}')
m=books['Monster']['Monster']; h=headers(m); levels={m.cell(r,h['Id']).value:m.cell(r,h['Level']).value for r in rows(m)}
s=books['Monster']['MonsterStat']; h=headers(s); pairs=[(s.cell(r,h['MonsterId']).value,s.cell(r,h['Level']).value) for r in rows(s)]; expected={(i,l) for i in levels for l in range(1,101)}
if len(pairs)!=len(set(pairs)) or set(pairs)!=expected: raise ValueError('MonsterStat coverage mismatch; resolve new/deleted monster IDs before applying')
s=books['World']['Spawn']; h=headers(s); q=refs['World']['Spawn']; j=headers(q)
for f in ['MinLevel','MaxLevel','Grade','GradeChancePermille','RespawnMs']:
 header=q.cell(1,j[f]).value if f in j else 'RespawnMs:uint'
 if f in h:
  if s.cell(1,h[f]).value!=header: raise ValueError(f'Spawn: incompatible {f}')
  continue
 col=s.max_column+1; s.cell(1,col,header)
 for r in rows(s):
  mid=s.cell(r,h['MonsterId']).value
  if mid not in levels: raise ValueError(f'Spawn unknown monster {mid}')
  s.cell(r,col,levels[mid] if f in ['MinLevel','MaxLevel'] else 0)
 print('Spawn: added',f)
print('Schema preparation successful; existing spawn coordinates and counts unchanged.')
if a.apply:
 backup=base.parent/('ML07E_backup_'+datetime.datetime.now().strftime('%Y%m%d_%H%M%S_%f')); backup.mkdir()
 with tempfile.TemporaryDirectory(dir=base) as tmp:
  for n,b in books.items(): b.save(pathlib.Path(tmp)/(n+'.xlsx'))
  for n in names: shutil.copy2(base/(n+'.xlsx'),backup/(n+'.xlsx'))
  try:
   for n in names: os.replace(pathlib.Path(tmp)/(n+'.xlsx'),base/(n+'.xlsx'))
  except BaseException:
   for n in names: shutil.copy2(backup/(n+'.xlsx'),base/(n+'.xlsx'))
   raise
 print('Applied. Backup:',backup)
else: print('DRY RUN: no files written. Use --apply after review.')
