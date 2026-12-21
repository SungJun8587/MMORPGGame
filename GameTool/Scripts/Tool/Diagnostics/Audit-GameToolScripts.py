#!/usr/bin/env python3
"""Read-only audit of GameTool scripts; legacy Tools directory is optional."""
import argparse
import hashlib
import json
import re
from pathlib import Path

EXTS = {'.ps1', '.py', '.bat', '.cmd'}
IGNORE = {'.git', 'bin', 'obj', '__pycache__', '.vs', 'node_modules'}

def sha(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            h.update(chunk)
    return h.hexdigest()

def scan(root):
    legacy = root / 'Tools'
    migrated = root / 'GameTool' / 'Scripts'
    if not migrated.is_dir():
        raise ValueError('Repository must contain GameTool/Scripts')
    old = sorted(p for p in legacy.rglob('*') if p.is_file() and p.suffix.lower() in EXTS and not any(x in IGNORE for x in p.parts)) if legacy.is_dir() else []
    new = sorted(p for p in migrated.rglob('*') if p.is_file() and p.suffix.lower() in EXTS and not any(x in IGNORE for x in p.parts))
    byname = {}
    for p in new: byname.setdefault(p.name.lower(), []).append(p)
    rows = []
    for p in old:
        matches = byname.get(p.name.lower(), [])
        rows.append({'legacy': p.relative_to(root).as_posix(), 'candidates': [x.relative_to(root).as_posix() for x in matches], 'classification': ('not_migrated' if not matches else 'byte_identical' if any(sha(p)==sha(x) for x in matches) else 'different_content')})
    # Conservative literal reference scan; findings require human review.
    refs=[]
    for p in root.rglob('*'):
        if not p.is_file() or p.suffix.lower() not in {'.cs','.ps1','.py','.bat','.cmd','.json','.props','.targets','.xml','.yml','.yaml'} or any(x in IGNORE for x in p.relative_to(root).parts): continue
        if p.stat().st_size > 2_000_000: continue
        try: lines=p.read_text(encoding='utf-8-sig').splitlines()
        except (UnicodeError,OSError): continue
        for i,line in enumerate(lines,1):
            if ('Tools/' in line or 'Tools\\' in line or 'Tools`/' in line) and not line.lstrip().startswith(('#','//')):
                refs.append({'file':p.relative_to(root).as_posix(),'line':i,'text':line.strip()[:240]})
    # Migration decisions are advisory: basename matches do not establish functional equivalence.
    for row in rows:
        name = Path(row['legacy']).name
        related = [r for r in refs if name.lower() in r['text'].lower()]
        row['reference_sites'] = [{'file': r['file'], 'line': r['line']} for r in related]
        if row['classification'] == 'byte_identical':
            row['recommendation'] = 'review_callers_then_remove_legacy_copy'
        elif row['classification'] == 'different_content':
            row['recommendation'] = 'manual_diff_required_keep_both'
        else:
            row['recommendation'] = 'classify_and_migrate_if_still_needed'
    return {'summary':{'legacy_tools_present':legacy.is_dir(),'legacy_scripts':len(old),'gametool_scripts':len(new),'not_migrated':sum(x['classification']=='not_migrated' for x in rows),'byte_identical':sum(x['classification']=='byte_identical' for x in rows),'different_content':sum(x['classification']=='different_content' for x in rows),'possible_references':len(refs)},'scripts':rows,'possible_references':refs,'gametool_inventory':[p.relative_to(root).as_posix() for p in new]}

def main():
    ap=argparse.ArgumentParser();ap.add_argument('--root',type=Path,required=True);ap.add_argument('--json',type=Path);ap.add_argument('--plan',type=Path);args=ap.parse_args()
    result=scan(args.root.resolve())
    print(json.dumps(result['summary'],ensure_ascii=False,indent=2))
    if not result['summary']['legacy_tools_present']:
        print('Legacy Tools folder absent (expected after migration); auditing GameTool/Scripts only.')
        for path in result['gametool_inventory']:
            print('[GameTool] '+path)
    else:
        for row in result['scripts']:
            print(f"[{row['classification']}] {row['legacy']} -> {', '.join(row['candidates']) or '(none)'}")
    if args.plan:
        args.plan.parent.mkdir(parents=True,exist_ok=True)
        plan = {'schema': 1, 'safety': 'Review only; no automatic deletion or migration',
                'actions': [{'source': r['legacy'], 'targets': r['candidates'],
                             'classification': r['classification'], 'recommendation': r['recommendation'],
                             'reference_sites': r['reference_sites']} for r in result['scripts']]}
        args.plan.write_text(json.dumps(plan,ensure_ascii=False,indent=2),encoding='utf-8')
        print('Migration plan:',args.plan)
    if args.json:
        args.json.parent.mkdir(parents=True,exist_ok=True)
        args.json.write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
        print('Report:',args.json)
if __name__=='__main__': main()
