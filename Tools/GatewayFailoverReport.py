"""Read-only SQL inventory via mysql CLI. Never authorizes failover."""
import argparse
import json
import subprocess
from pathlib import Path

FIELDS = ('persistent_guard','account_claims','nonreleased_characters','inconsistent_characters','incomplete_recovery','producer_mismatch')
SQL = Path(__file__).resolve().parent.parent / 'GameServer/Persistence/Operations/InspectGatewayFailover.sql'

def parse(output, database):
    rows = output.splitlines()
    if not rows:
        raise ValueError('missing inventory')
    first = rows[0].split('\t')
    if len(first) != 8 or first[0] != database or not first[1]:
        raise ValueError('unexpected inventory')
    def count(value):
        if not value.isascii() or not value.isdecimal():
            raise ValueError('invalid count')
        return int(value)
    counts = dict(zip(FIELDS, map(count, first[2:])))
    groups = []
    for line in rows[1:]:
        row = line.split('\t')
        if len(row) != 7:
            raise ValueError('invalid recovery group')
        groups.append(dict(worldId=count(row[0]), serverId=row[1], epoch=count(row[2]), instanceId=row[3], kind=count(row[4]), phase=count(row[5]), records=count(row[6])))
    if sum(g['records'] for g in groups) != counts['incomplete_recovery']:
        raise ValueError('inconsistent recovery inventory')
    return dict(database=database, observedUtc=first[1], counts=counts, recoveryGroups=groups, sqlInventoryClear=not any(counts.values()), failoverAuthorized=False, redisVerified=False, journalVerified=False, externalFenceVerified=False)

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--defaults-file', required=True, type=Path)
    p.add_argument('--database', required=True)
    p.add_argument('--mysql', default='mysql')
    a = p.parse_args()
    try:
        if not a.defaults_file.is_file() or not a.database or a.database.startswith('-'):
            raise ValueError('invalid connection options')
        result = subprocess.run([a.mysql, '--defaults-file='+str(a.defaults_file.resolve()), '--batch', '--skip-column-names', '--connect-timeout=5', '--database='+a.database], input=SQL.read_text(encoding='utf-8'), text=True, capture_output=True, timeout=30, check=True)
        report = parse(result.stdout, a.database)
        print(json.dumps(report, indent=2))
        return 0 if report['sqlInventoryClear'] else 2
    except (OSError, ValueError, subprocess.SubprocessError):
        print(json.dumps({'failoverAuthorized':False,'error':'inventory unavailable; inspect connection and schema privately'}))
        return 1

if __name__ == '__main__':
    raise SystemExit(main())
