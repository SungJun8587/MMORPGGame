#!/usr/bin/env python3
"""Read-only R4 baseline and R3 regression evidence audit. Python 3.8+."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

MANIFEST = 'Docs/GS03L_R4_Full_Manifest.json'
REQUIRED = ('preflight serverBuild core persistence gateway zone crossDrain doctorBuild '
            'doctorHelp stressBuild stress crashBuild crash zoneLoadBuild zoneLoadNormal '
            'zoneLoadBudget relayBuild relayBench gatewayLoadBuild mysqlBuild').split()
MINIMUM = dict(core=147, persistence=70, gateway=9, zone=17, crossDrain=2)


def read_json(path):
    with path.open(encoding='utf-8-sig') as stream:
        return json.load(stream)


def safe_file(root, relative):
    if (not isinstance(relative, str) or not relative or '\\' in relative or ':' in relative
            or any(p in ('', '.', '..') for p in relative.split('/'))):
        raise ValueError('invalid relative path')
    path = (root / relative).resolve()
    path.relative_to(root.resolve())
    return path


def audit_baseline(root):
    result = dict(status='Failed', verified=0, csharp_bom=0, projects=0, solutions=0,
                  migrations=0, issues=[])
    issues = result['issues']
    manifest = read_json(root / MANIFEST)
    entries = manifest['files']
    if (manifest['format'] != 'GS03L-R4-Full-1' or len(entries) != 742
            or manifest['manifested_files'] != len(entries)):
        raise ValueError('unexpected R4 manifest format/count')
    seen = set()
    migration_numbers = []
    for entry in entries:
        rel = entry['path']
        path = safe_file(root, rel)
        if rel.casefold() in seen:
            raise ValueError('duplicate R4 manifest path')
        seen.add(rel.casefold())
        if not path.is_file():
            issues.append('MISSING ' + rel)
            continue
        data = path.read_bytes()
        if len(data) != entry['size'] or hashlib.sha256(data).hexdigest() != entry['sha256']:
            issues.append('DRIFT ' + rel)
        else:
            result['verified'] += 1
        if path.suffix.lower() == '.cs':
            try:
                if not data.startswith(b'\xef\xbb\xbf'):
                    raise ValueError('no BOM')
                data.decode('utf-8-sig', errors='strict')
                result['csharp_bom'] += 1
            except (UnicodeError, ValueError):
                issues.append('INVALID UTF8 BOM ' + rel)
        elif path.suffix.lower() == '.csproj':
            result['projects'] += 1
        elif path.suffix.lower() == '.sln':
            result['solutions'] += 1
        if rel.startswith('GameServer/Persistence/Schema/') and path.suffix.lower() == '.sql':
            match = re.match(r'^(\d{3})_', path.name)
            if match:
                migration_numbers.append(int(match.group(1)))
    result['migrations'] = len(migration_numbers)
    if sorted(migration_numbers) != list(range(1, 42)):
        issues.append('migration sequence is not exactly 001-041')
    for key, expected in [('csharp_bom', 571), ('projects', 29), ('solutions', 3)]:
        if result[key] != expected:
            issues.append('unexpected ' + key + ' count')
    result['status'] = 'Passed' if not issues else 'Failed'
    return result


def audit_evidence(status_path):
    result = dict(status='NotRun', checked_steps=[], issues=[], external_services_evidence_consistent=False,
                  source_binding_verified=False, production_ready=False)
    if status_path is None:
        result['issues'].append('No R3 run-status.json supplied')
        return result
    report = read_json(status_path)
    if report.get('Format') != 'GS03L-R3-1' or report.get('RunnerRevision') != 'R3-Fix1':
        result.update(status='Failed', issues=['Wrong runner format/revision'])
        return result
    if report.get('Status') == 'ReportSelfTestPassed':
        result['issues'].append('ReportSelfTestPassed is not regression execution')
        return result
    if report.get('Status') != 'SelectedRegressionPassed' or report.get('Error') is not None or not report.get('Finished'):
        result.update(status='Failed', issues=['R3 did not finish successfully'])
        return result
    issues = result['issues']
    steps = report['Steps']
    root = status_path.parent
    minimum = dict(MINIMUM)
    required = list(REQUIRED)
    for flag, name, count in [('MySqlRequested', 'mysqlTests', 9), ('DatabaseProbesRequested', 'databaseProbes', 2)]:
        if report.get(flag) is True:
            required.append(name)
            minimum[name] = count
        elif report.get(flag) is not False or steps.get(name, {}).get('Status') != 'SkippedNotRequested':
            issues.append('Invalid optional stage status: ' + name)
    for name in required:
        step = steps.get(name, {})
        if (step.get('Status') != 'Passed' or type(step.get('ExitCode')) is not int
                or step['ExitCode'] != 0 or step.get('Error') is not None):
            issues.append('Stage not passed: ' + name)
            continue
        try:
            evidence = step.get('Evidence') or {}
            if name in minimum:
                trx = ET.parse(safe_file(root, name + '.trx')).getroot()
                counter = trx.find('.//{*}ResultSummary/{*}Counters')
                values = {key: int(counter.attrib[key.lower()]) for key in ('Total', 'Executed', 'Passed', 'Failed')}
                if (values['Total'] < minimum[name] or values['Executed'] != values['Total']
                        or values['Passed'] != values['Total'] or values['Failed'] != 0
                        or evidence.get('Trx') != name + '.trx'
                        or any(evidence.get(k) != v for k, v in values.items())):
                    raise ValueError('TRX mismatch')
            elif name == 'stress':
                data = read_json(safe_file(root, 'stress/summary.json'))
                if (data.get('Status') != 'Passed' or type(data.get('MeasuredRounds')) is not int
                        or not 2 <= data['MeasuredRounds'] <= 20
                        or data['MeasuredRounds'] != evidence.get('MeasuredRounds')
                        or data.get('RetainedGrowthBytes') != evidence.get('RetainedGrowthBytes')
                        or evidence.get('Summary') != 'stress/summary.json'):
                    raise ValueError('stress mismatch')
            elif name == 'crash':
                data = read_json(safe_file(root, 'crash-report.json'))
                n = data.get('ExpectedCases')
                if (data.get('Status') != 'Passed' or type(n) is not int or not 7 <= n <= 70 or n % 7
                        or n != data.get('PassedCases') or n != evidence.get('PassedCases')
                        or len(data['Cases']) != n or any(c.get('Status') != 'Passed' for c in data['Cases'])
                        or evidence.get('Report') != 'crash-report.json'):
                    raise ValueError('crash mismatch')
            elif name in ('zoneLoadNormal', 'zoneLoadBudget'):
                raw = safe_file(root, name + '.stdout.log').read_bytes()
                log = raw.decode('utf-16' if raw.startswith((b'\xff\xfe', b'\xfe\xff')) else 'utf-8-sig', errors='replace')
                counts = re.search(r'accepted=(\d+) rejected=(\d+) completed=(\d+)', log)
                ticks = re.search(r'ticks=(\d+)', log)
                pending = re.search(r'pendingAfterStop=(\d+)', log)
                if not all((counts, ticks, pending)):
                    raise ValueError('load evidence missing')
                a, r, c = map(int, counts.groups())
                values = dict(Accepted=a, Rejected=r, Completed=c, Ticks=int(ticks[1]), PendingAfterStop=int(pending[1]))
                if a <= 0 or a != c or values['Ticks'] <= 0 or values['PendingAfterStop'] != 0 or any(evidence.get(k) != v for k, v in values.items()):
                    raise ValueError('load mismatch')
            result['checked_steps'].append(name)
        except (OSError, ValueError, KeyError, TypeError, AttributeError, ET.ParseError):
            issues.append('Missing/invalid supporting evidence: ' + name)
    result['status'] = 'Consistent' if not issues else 'Failed'
    result['external_services_evidence_consistent'] = not issues and all(report.get(k) is True for k in ('MySqlRequested', 'DatabaseProbesRequested'))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path(__file__).resolve().parent.parent)
    group = parser.add_mutually_exclusive_group()
    group.add_argument('--run-dir', type=Path)
    group.add_argument('--status', type=Path)
    parser.add_argument('--report', type=Path, help='Create a new JSON result; never overwrite')
    args = parser.parse_args()
    status = args.status or (args.run_dir / 'run-status.json' if args.run_dir else None)
    try:
        baseline = audit_baseline(args.root.resolve())
        runtime = audit_evidence(status)
        report = dict(format='GS04A-1', baseline=baseline, regression=runtime,
                      production_ready=False)
        output = json.dumps(report, indent=2, ensure_ascii=True)
        print(output)
        if args.report:
            with args.report.open('x', encoding='utf-8') as f:
                f.write(output + '\n')
        if baseline['status'] != 'Passed' or runtime['status'] == 'Failed':
            return 1
        return 0 if runtime['status'] == 'Consistent' else 2
    except (OSError, ValueError, KeyError, TypeError, AttributeError, ET.ParseError) as e:
        print('Audit could not complete: ' + type(e).__name__, file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())
