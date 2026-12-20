#!/usr/bin/env python3
"""GS04-H: bounded offline zone load and opt-in loopback gateway handshake benchmark."""
import argparse
import datetime as dt
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import uuid

ROOT = Path(__file__).resolve().parent.parent
ZONE = 'GameServer/Tools/ZoneLoad/Game.ZoneLoad.csproj'
GATEWAY = 'GameServer/Tools/GatewayLoadTest/Game.GatewayLoadTest.csproj'
PROPS = ['-p:SkipXlsxGeneration=true', '-p:CoreIsolatedOutput=true']
METRICS = ('seconds','accepted','rejected','completed','acceptedPerSecond','ticks','skipped','overrun','peakPending','pendingBeforeStop','pendingAfterStop','inboxTimeLimited','allocatedBytes','avgTickUs','maxTickUs')


def parse_zone(stdout):
    found = dict(re.findall(r'\b([A-Za-z][A-Za-z0-9]*)=([0-9]+(?:\.[0-9]+)?)', stdout))
    if any(k not in found for k in METRICS):
        raise ValueError('incomplete ZoneLoad metrics: ' + ', '.join(k for k in METRICS if k not in found))
    result = {k: float(found[k]) if k in ('seconds','acceptedPerSecond','avgTickUs','maxTickUs') else int(found[k]) for k in METRICS}
    if result['seconds'] <= 0 or result['ticks'] <= 0 or result['accepted'] < 0 or result['rejected'] < 0:
        raise ValueError('invalid ZoneLoad counters')
    return result


def assess_zone(m, max_reject_percent, max_tick_us, max_overrun_percent):
    attempted = m['accepted'] + m['rejected']
    rejection = 100.0 * m['rejected'] / attempted if attempted else 100.0
    overrun = 100.0 * m['overrun'] / m['ticks']
    reasons = []
    if m['completed'] != m['accepted'] or m['pendingAfterStop'] != 0:
        reasons.append('work not fully drained')
    if rejection > max_reject_percent:
        reasons.append('rejection percentage above limit')
    if m['maxTickUs'] > max_tick_us:
        reasons.append('maximum tick time above limit')
    if overrun > max_overrun_percent:
        reasons.append('tick overrun percentage above limit')
    return {'passed': not reasons, 'rejectionPercent': round(rejection, 3),
            'overrunPercent': round(overrun, 3), 'reasons': reasons}


def check_gateway_config(path):
    data = json.loads(Path(path).read_text(encoding='utf-8-sig'))
    if not isinstance(data, dict):
        raise ValueError('gateway config must be an object')
    allowed = {'Host','Port','Clients','StartsPerSecond','TimeoutMs','HoldMs','Version','Attempts','BackoffMs','MaxBackoffMs'}
    if set(data) - allowed:
        raise ValueError('unexpected gateway config fields')
    ip = ipaddress.ip_address(data.get('Host', '127.0.0.1'))
    if not ip.is_loopback:
        raise ValueError('gateway benchmark requires a loopback address')
    port = data.get('Port', 0)
    clients = data.get('Clients', 0)
    attempts = data.get('Attempts', 1)
    if type(port) is not int or not 1 <= port <= 65535:
        raise ValueError('gateway port must be 1..65535')
    if type(clients) is not int or not 1 <= clients <= 1000:
        raise ValueError('gateway clients must be 1..1000')
    if type(attempts) is not int or not 1 <= attempts <= 5 or clients * attempts > 2000:
        raise ValueError('gateway attempts exceed safe limit')
    return data


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def save_report(path, report):
    tmp = path.with_suffix('.tmp')
    with tmp.open('w', encoding='utf-8') as f:
        json.dump(report, f, indent=2, ensure_ascii=False)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)


def run_command(cmd, log, timeout):
    start = time.monotonic()
    with log.open('wb') as stream:
        proc = subprocess.Popen(cmd, cwd=ROOT, stdout=stream, stderr=subprocess.STDOUT,
                                start_new_session=(os.name != 'nt'))
        try:
            rc = proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            if os.name == 'nt':
                subprocess.run(['taskkill.exe', '/PID', str(proc.pid), '/T', '/F'],
                               stdout=stream, stderr=subprocess.STDOUT, timeout=30)
            else:
                import signal
                os.killpg(proc.pid, signal.SIGKILL)
            proc.wait(timeout=30)
            raise RuntimeError('process timeout: ' + log.name)
    return rc, round(time.monotonic() - start, 3)


def gateway_summary(path):
    data = json.loads(path.read_text(encoding='utf-8'))
    required = ('requested', 'started', 'attempts', 'successfulClients', 'cancelled', 'p95Ms', 'p99Ms')
    if any(k not in data for k in required):
        raise ValueError('gateway summary missing fields')
    return data


def main(argv=None):
    p = argparse.ArgumentParser(description='GS04-H bounded offline/loopback load gate')
    mode = p.add_mutually_exclusive_group(required=True)
    mode.add_argument('--preflight', action='store_true')
    mode.add_argument('--zone', action='store_true', help='run bounded in-process zone workloads')
    mode.add_argument('--gateway-local', metavar='CONFIG', help='opt-in loopback-only handshake load')
    p.add_argument('--seconds', type=int, default=15)
    p.add_argument('--producers', type=int, default=4)
    p.add_argument('--rate', type=int, default=1000)
    p.add_argument('--max-reject-percent', type=float, default=5.0)
    p.add_argument('--max-tick-us', type=int, default=50000)
    p.add_argument('--max-overrun-percent', type=float, default=10.0)
    p.add_argument('--max-gateway-p95-ms', type=float, default=500.0)
    p.add_argument('--timeout', type=int, default=300)
    args = p.parse_args(argv)
    if not 1 <= args.seconds <= 120 or not 1 <= args.producers <= 16 or not 1 <= args.rate <= 20000:
        p.error('seconds 1..120, producers 1..16, rate 1..20000')
    if not 0 <= args.max_reject_percent <= 100 or not 1 <= args.max_tick_us <= 1000000 or not 0 <= args.max_overrun_percent <= 100:
        p.error('invalid zone thresholds')
    if not 1 <= args.max_gateway_p95_ms <= 30000 or not 30 <= args.timeout <= 3600:
        p.error('invalid gateway threshold or timeout')
    config = None
    if args.gateway_local:
        try:
            config = check_gateway_config(args.gateway_local)
        except (OSError, ValueError, TypeError, json.JSONDecodeError) as exc:
            p.error('unsafe gateway config: ' + str(exc))
    dotnet = shutil.which('dotnet')
    if not dotnet:
        p.error('.NET SDK is required')
    for rel in ([ZONE, GATEWAY] if args.preflight else [GATEWAY if config else ZONE]):
        if not (ROOT / rel).is_file():
            p.error('missing project: ' + rel)
    out = ROOT / 'Logs' / 'GS04H' / (dt.datetime.now().strftime('%Y%m%d-%H%M%S') + '-' + uuid.uuid4().hex[:8])
    out.mkdir(parents=True)
    report_file = out / 'run-status.json'
    report = {'format':'GS04H-1', 'status':'Running', 'mode': 'preflight' if args.preflight else ('gateway-local' if config else 'zone'),
              'operationalReadinessVerified':False, 'steps':{}, 'startedUtc':dt.datetime.now(dt.timezone.utc).isoformat()}
    save_report(report_file, report)
    print('Report directory:', out)
    try:
        if args.preflight:
            rc, elapsed = run_command([dotnet, '--version'], out / 'sdk.log', 30)
            if rc: raise RuntimeError('SDK check failed')
            report['steps']['sdk'] = {'status':'Passed','elapsedSeconds':elapsed}
            report['status'] = 'PreflightPassed_NoLoadExecuted'
            return 2
        project = GATEWAY if config else ZONE
        rc, elapsed = run_command([dotnet,'build',project,'-c','Release','--nologo'] + PROPS, out / 'build.log', args.timeout)
        if rc: raise RuntimeError('build failed: exit ' + str(rc))
        report['steps']['build'] = {'status':'Passed','elapsedSeconds':elapsed,'logSha256':digest(out/'build.log')}
        save_report(report_file, report)
        base = [dotnet,'run','--no-build','-c','Release','--project',project] + PROPS + ['--']
        if config:
            # Save a sanitized config to the report directory for immutable evidence.
            config_path = out / 'gateway-config.json'
            config_path.write_text(json.dumps(config,indent=2),encoding='utf-8')
            result_dir = out / 'gateway-results'
            cmd = base + ['--local-test',str(config_path),str(result_dir)]
            timeout = min(args.timeout, max(30, int(config['Clients'] * config.get('Attempts',1) * 2 + config.get('HoldMs',0)/1000 + 30)))
        else:
            cmd = base + [str(args.seconds),str(args.producers),str(args.rate),'0']
            timeout = min(args.timeout, args.seconds + 90)
        rc, elapsed = run_command(cmd, out / 'load.log', timeout)
        if rc: raise RuntimeError('load process failed: exit ' + str(rc))
        if config:
            summary = gateway_summary(result_dir / 'summary.json')
            if summary['cancelled'] or summary['started'] != config['Clients'] or summary['successfulClients'] != config['Clients'] or summary['p95Ms'] is None or summary['p95Ms'] > args.max_gateway_p95_ms:
                raise RuntimeError('gateway results did not meet handshake/latency threshold')
            report['steps']['load'] = {'status':'Passed','elapsedSeconds':elapsed,'summary':summary,
                                       'maxP95Ms':args.max_gateway_p95_ms}
        else:
            metrics = parse_zone((out / 'load.log').read_text(encoding='utf-8-sig',errors='replace'))
            assessment = assess_zone(metrics,args.max_reject_percent,args.max_tick_us,args.max_overrun_percent)
            report['steps']['load'] = {'status':'Passed' if assessment['passed'] else 'Failed',
                                       'elapsedSeconds':elapsed,'metrics':metrics,'assessment':assessment}
            if not assessment['passed']:
                raise RuntimeError('zone metrics exceeded thresholds: ' + ', '.join(assessment['reasons']))
        report['status'] = 'SelectedLoadPassed_NotProductionCertified'
        return 0
    except Exception as exc:
        report['status'] = 'Failed'
        report['error'] = str(exc)
        print('FAILED:',str(exc),file=sys.stderr)
        return 1
    finally:
        report['finishedUtc'] = dt.datetime.now(dt.timezone.utc).isoformat()
        save_report(report_file, report)

if __name__ == '__main__':
    sys.exit(main())
