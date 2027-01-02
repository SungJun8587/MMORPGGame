import argparse, hashlib, json, pathlib, shutil, datetime, uuid, re
p=argparse.ArgumentParser(); p.add_argument('--apply',action='store_true'); a=p.parse_args()
base=pathlib.Path(__file__).resolve().parent; root=base.parents[1]
entries=json.loads((base/'Migration-CFG37-HF4.json').read_text(encoding='utf-8'))
def digest(p): return hashlib.sha256(p.read_bytes()).hexdigest()
active=[]
for e in entries:
    src=root/e['source']
    if 'target' in e:
        dst=root/e['target']
        if not dst.is_file() or digest(dst)!=e['targetSha256']: raise SystemExit('Target missing/changed: '+str(dst))
    if not src.exists(): continue
    if src.is_symlink() or not src.is_file() or digest(src)!=e['sha256']: raise SystemExit('Source changed: '+str(src))
    active.append(src); print('[PLAN]',src.relative_to(root))
# Conservative scan of tracked-style source files; historical migration scripts are excluded explicitly.
ignore=set(active)|{root/'GameTool/Scripts/Server/Process/Move-BatchFinalLayout.ps1',root/'GameTool/Scripts/Server/Process/Move-TopologyStackLayout.ps1',base/'Complete-CFG37-HF4.py',base/'Migration-CFG37-HF4.json'}
import os
names={x.name.lower() for x in active}; hits=[]
for folder, dirs, fs in os.walk(root):
    dirs[:]=[x for x in dirs if x.lower() not in {'.git','.vs','bin','obj','assets','packages','node_modules','backup','__pycache__'} and not x.lower().startswith(('legacydeploymentbackup-','deploymentbackup-','hf4-backup-'))]
    for f in fs:
        q=pathlib.Path(folder)/f
        if q in ignore or q.suffix.lower() not in {'.bat','.cmd','.ps1','.py','.cs','.json','.csproj','.sln','.yml','.yaml','.props','.targets'}: continue
        if q.is_symlink(): continue
        raw=q.read_bytes(); s=raw.decode('utf-16' if raw.startswith((b'\xff\xfe',b'\xfe\xff')) else 'utf-8-sig',errors='replace').lower()
        # The exact documentation comment in the relocated topology script is not an old path.
        if q == root/'GameTool/Scripts/Server/Process/Start-LocalTopology.ps1':
            s = '\n'.join(line for line in s.splitlines() if line.strip() != '# build is handled by tools/deployment/local/start-local.bat. use the managed topology and wait for verified stack readiness.')
        for n in names:
            # Same-name relocated wrappers are allowed only when referenced from the new Local directory.
            if n in s and not (q.parent==base/'Local' and (q.parent/n).is_file()): hits.append((str(q.relative_to(root)),n))
if hits:
    for h in hits: print('[REFERENCE]',*h)
    raise SystemExit('Review remaining references before removal.')
if not a.apply: print('[PREVIEW] No files removed.'); raise SystemExit(0)
if input('Local game processes stopped, migration complete, and backups verified? [Y/N]: ').strip().upper()!='Y': raise SystemExit('Cancelled')
backup=root/('HF4-Backup-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S')+'-'+uuid.uuid4().hex[:8])
for src in active:
    dst=backup/src.relative_to(root); dst.parent.mkdir(parents=True,exist_ok=True); shutil.copy2(src,dst)
    if digest(src)!=digest(dst): raise SystemExit('Backup mismatch')
for src in active:
    e=next(e for e in entries if root/e['source']==src)
    if digest(src)!=e['sha256']: raise SystemExit('Source changed during migration')
for src in active: src.unlink(); print('[REMOVED]',src.relative_to(root))
print('[PASS] Backup:',backup)
