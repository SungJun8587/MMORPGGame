"""Synthetic evidence tests; these are not game server regression tests."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('audit', Path(__file__).with_name('Audit-GS04A.py'))
audit = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.path = self.root / 'run-status.json'
        self.report = dict(Format='GS03L-R3-1', RunnerRevision='R3-Fix1', Status='SelectedRegressionPassed',
                           Error=None, Finished='test', MySqlRequested=False, DatabaseProbesRequested=False,
                           Steps={n: dict(Status='Passed', ExitCode=0) for n in audit.REQUIRED})
        steps = self.report['Steps']
        for n in ('mysqlTests', 'databaseProbes'):
            steps[n] = dict(Status='SkippedNotRequested')
        for n, total in audit.MINIMUM.items():
            (self.root / (n + '.trx')).write_text(f'<TestRun xmlns="urn:test"><ResultSummary><Counters total="{total}" executed="{total}" passed="{total}" failed="0"/></ResultSummary></TestRun>')
            steps[n]['Evidence'] = dict(Total=total, Executed=total, Passed=total, Failed=0, Trx=n+'.trx')
        (self.root / 'stress').mkdir()
        (self.root / 'stress/summary.json').write_text(json.dumps(dict(Status='Passed', MeasuredRounds=3, RetainedGrowthBytes=25)))
        steps['stress']['Evidence'] = dict(MeasuredRounds=3, RetainedGrowthBytes=25, Summary='stress/summary.json')
        (self.root / 'crash-report.json').write_text(json.dumps(dict(Status='Passed', ExpectedCases=7, PassedCases=7, Cases=[dict(Status='Passed') for _ in range(7)])))
        steps['crash']['Evidence'] = dict(PassedCases=7, Report='crash-report.json')
        for n in ('zoneLoadNormal', 'zoneLoadBudget'):
            (self.root / (n + '.stdout.log')).write_text('accepted=10 rejected=1 completed=10 ticks=5 pendingAfterStop=0')
            steps[n]['Evidence'] = dict(Accepted=10, Rejected=1, Completed=10, Ticks=5, PendingAfterStop=0)

    def check(self):
        self.path.write_text(json.dumps(self.report))
        return audit.audit_evidence(self.path)

    def test_consistent_synthetic_fixture(self):
        r = self.check()
        self.assertEqual(r['status'], 'Consistent', r)
        self.assertEqual(len(r['checked_steps']), 20)
        self.assertFalse(r['production_ready'])
        self.assertFalse(r['source_binding_verified'])

    def test_self_test_is_not_execution(self):
        self.report['Status'] = 'ReportSelfTestPassed'
        self.assertEqual(self.check()['status'], 'NotRun')

    def test_missing_trx(self):
        (self.root / 'core.trx').unlink()
        self.assertEqual(self.check()['status'], 'Failed')

    def test_failed_exit(self):
        self.report['Steps']['serverBuild']['ExitCode'] = 1
        self.assertEqual(self.check()['status'], 'Failed')

    def test_crash_count_mismatch(self):
        self.report['Steps']['crash']['Evidence']['PassedCases'] = 8
        self.assertEqual(self.check()['status'], 'Failed')

    def test_load_not_drained(self):
        (self.root / 'zoneLoadNormal.stdout.log').write_text('accepted=10 rejected=0 completed=9 ticks=5 pendingAfterStop=1')
        self.assertEqual(self.check()['status'], 'Failed')

    def test_requested_mysql_not_run(self):
        self.report['MySqlRequested'] = True
        self.assertEqual(self.check()['status'], 'Failed')

    def test_no_report(self):
        self.assertEqual(audit.audit_evidence(None)['status'], 'NotRun')

    def test_path_escape(self):
        with self.assertRaises(ValueError):
            audit.safe_file(self.root, '../outside')


if __name__ == '__main__':
    unittest.main()
