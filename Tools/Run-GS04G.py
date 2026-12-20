#!/usr/bin/env python3
"""GS04-G explicitly opted-in integration gate. Python 3.8+, .NET 8."""
import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent
PROPS = ['-p:SkipXlsxGeneration=true', '-p:CoreIsolatedOutput=true']
CASES = [
    ('mysql_persistence', 'GameServer/Tests/GS01DA/Game.Persistence.GS01DA.MySql.Tests.csproj',
     'FullyQualifiedName~MySqlSaveIntegrityTests|FullyQualifiedName~GS01DBMySqlJournalTests|FullyQualifiedName~GS01DCMySqlEvidenceTests|FullyQualifiedName~GS01DEMySqlConcurrencyTests'),
    ('mysql_core', 'Library/Core/Tests/Core.Tests.csproj',
     'FullyQualifiedName~DataIntegrationTests'),
    ('redis_lease', 'Library/Core/Tests/Core.Tests.csproj',
     'FullyQualifiedName~RedisDistributedLeaseTests'),
]


def db_name(conn):
    # Connection string is never persisted, printed or used in process args.
    matches = re.findall(r'(?:^|;)\s*(?:database|initial\s+catalog)\s*=\s*([^;]*)', conn, flags=re.I)
    return matches[-1].strip().strip('"\'') if matches else ''


def check_db(conn, confirmed):
    name = db_name(conn)
    if not re.fullmatch(r'gs01da_test[a-zA-Z0-9_]*', name):
        raise ValueError('Only disposable gs01da_test* databases are allowed')
    if name != confirmed:
        raise ValueError('Confirmation database name does not match the connection string')
    return name


def sha256(path):
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            h.update(chunk)
    return h.hexdigest()


def trx_result(path):
    root = ET.parse(path).getroot()
    counters = root.find('.//{*}Counters')
    if counters is None:
        raise RuntimeError('TRX counters absent')
    total = int(counters.get('total', '0'))
    executed = int(counters.get('executed', '0'))
    passed = int(counters.get('passed', '0'))
    if total == 0 or total != executed or executed != passed:
        raise RuntimeError('TRX has missing, skipped or failed tests')
    for key in ('failed', 'error', 'timeout', 'aborted', 'notExecuted', 'inconclusive'):
        if int(counters.get(key, '0')):
            raise RuntimeError('TRX has non-passing tests: ' + key)
    results = root.findall('.//{*}UnitTestResult')
    if len(results) != total or any(r.get('outcome') != 'Passed' for r in results):
        raise RuntimeError('TRX result list incomplete')
    return {'total': total, 'passed': passed, 'sha256': sha256(path)}


def write_report(out, report):
    tmp = out / 'run-status.tmp'
    with tmp.open('w', encoding='utf-8') as f:
        json.dump(report, f, indent=2, ensure_ascii=False)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, out / 'run-status.json')


def main(argv=None):
    p = argparse.ArgumentParser(description='GS04-G live integration test gate')
    p.add_argument('--preflight', action='store_true', help='check source and SDK without connecting to DB/Redis')
    p.add_argument('--live', action='store_true', help='explicitly permit test DB and Redis access')
    p.add_argument('--confirm-disposable-db', default='', metavar='NAME', help='exact disposable DB name')
    p.add_argument('--mysql-only', action='store_true')
    p.add_argument('--redis-only', action='store_true')
    p.add_argument('--confirm-redis-host', default='', metavar='HOST', help='exact isolated Redis hostname')
    p.add_argument('--timeout', type=int, default=600)
    args = p.parse_args(argv)
    if args.mysql_only and args.redis_only:
        p.error('select at most one of --mysql-only and --redis-only')
    if args.live == args.preflight:
        p.error('choose exactly one of --preflight or --live')
    if not 60 <= args.timeout <= 3600:
        p.error('timeout must be 60..3600 seconds')
    dotnet = shutil.which('dotnet')
    if not dotnet:
        p.error('.NET SDK not found in PATH')
    for _, project, _ in CASES:
        if not (ROOT / project).is_file():
            p.error('missing test project: ' + project)
    selected = [x for x in CASES if (not args.mysql_only or x[0].startswith('mysql'))
                and (not args.redis_only or x[0].startswith('redis'))]
    if args.live:
        if any(x[0].startswith('mysql') for x in selected):
            mysql = os.environ.get('GS01DA_MYSQL', '')
            core_mysql = os.environ.get('CORE_DATA_TEST_DB', '')
            if not mysql or not core_mysql:
                p.error('set GS01DA_MYSQL and CORE_DATA_TEST_DB for isolated test DB')
            try:
                db = check_db(mysql, args.confirm_disposable_db)
                check_db(core_mysql, args.confirm_disposable_db)
            except ValueError as e:
                p.error(str(e))
        if any(x[0].startswith('redis') for x in selected):
            host = os.environ.get('CORE_TEST_REDIS_HOST', '')
            if not host:
                p.error('set CORE_TEST_REDIS_HOST for isolated test Redis')
            if host != args.confirm_redis_host:
                p.error('confirm isolated Redis host with --confirm-redis-host')
    out = ROOT / 'Logs' / 'GS04G' / (datetime.datetime.now().strftime('%Y%m%d-%H%M%S') + '-' + uuid.uuid4().hex[:8])
    out.mkdir(parents=True)
    report = {'format': 'GS04G-1', 'status': 'Running', 'mode': 'Live' if args.live else 'Preflight',
              'selected': [x[0] for x in selected], 'steps': {}, 'operationalReadinessVerified': False}
    write_report(out, report)
    print('Report directory:', out)
    try:
        if args.preflight:
            result = subprocess.run([dotnet, '--version'], cwd=ROOT, capture_output=True, text=True, timeout=30)
            if result.returncode:
                raise RuntimeError('dotnet --version failed')
            report['sdkVersion'] = result.stdout.strip()
            report['status'] = 'PreflightPassed_NoLiveTests'
            return 0
        for name, project, filt in selected:
            log = out / (name + '.log')
            trx = out / (name + '.trx')
            cmd = [dotnet, 'test', project, '-c', 'Release', '--filter', filt,
                   '--results-directory', str(out), '--logger', 'trx;LogFileName=' + trx.name,
                   '--blame-hang-timeout', '4m', '--blame-hang-dump-type', 'none'] + PROPS
            report['steps'][name] = {'status': 'Running'}
            write_report(out, report)
            start = time.monotonic()
            with log.open('wb') as f:
                # All secrets remain in environment, not arguments or report.
                proc = subprocess.Popen(cmd, cwd=ROOT, stdout=f, stderr=subprocess.STDOUT)
                try:
                    rc = proc.wait(timeout=args.timeout)
                except subprocess.TimeoutExpired:
                    if os.name == 'nt':
                        subprocess.run(['taskkill.exe', '/PID', str(proc.pid), '/T', '/F'],
                                       stdout=f, stderr=subprocess.STDOUT, timeout=30)
                    else:
                        proc.kill()
                    proc.wait(timeout=30)
                    raise RuntimeError(name + ' timed out')
            if rc:
                raise RuntimeError(name + ' failed with exit code ' + str(rc))
            evidence = trx_result(trx)
            report['steps'][name] = {'status': 'Passed', 'elapsedMs': round((time.monotonic()-start)*1000),
                                     'trx': trx.name, 'evidence': evidence, 'logSha256': sha256(log)}
            write_report(out, report)
        report['status'] = 'SelectedLiveIntegrationPassed'
        return 0
    except Exception as exc:
        report['status'] = 'Failed'
        report['error'] = str(exc)  # No connection strings included.
        print('FAILED:', str(exc), file=sys.stderr)
        return 1
    finally:
        report['finishedUtc'] = datetime.datetime.now(datetime.timezone.utc).isoformat()
        write_report(out, report)


if __name__ == '__main__':
    sys.exit(main())
