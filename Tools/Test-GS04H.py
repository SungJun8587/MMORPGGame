#!/usr/bin/env python3
"""No network/.NET required; synthetic tests for the GS04-H evaluator."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('gs04h',Path(__file__).with_name('Run-GS04H.py'))
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)
SAMPLE = '''seconds=10.123 accepted=1000 rejected=0 completed=1000 acceptedPerSecond=98.8
 ticks=200 skipped=0 overrun=1 peakPending=10 pendingBeforeStop=0 pendingAfterStop=0 inboxTimeLimited=0 allocatedBytes=100
 avgTickUs=200.1 maxTickUs=1000.0 tickBuckets=1,2,3'''

class Tests(unittest.TestCase):
    def test_parse(self):
        self.assertEqual(mod.parse_zone(SAMPLE)['accepted'],1000)
    def test_missing_metric_fails(self):
        with self.assertRaises(ValueError):mod.parse_zone('accepted=10')
    def test_good_assessment(self):
        self.assertTrue(mod.assess_zone(mod.parse_zone(SAMPLE),5,50000,10)['passed'])
    def test_drain_failure(self):
        m=mod.parse_zone(SAMPLE);m['pendingAfterStop']=1
        self.assertFalse(mod.assess_zone(m,5,50000,10)['passed'])
    def test_rejection_failure(self):
        m=mod.parse_zone(SAMPLE);m['rejected']=100
        self.assertFalse(mod.assess_zone(m,5,50000,10)['passed'])
    def test_overrun_failure(self):
        m=mod.parse_zone(SAMPLE);m['overrun']=100
        self.assertFalse(mod.assess_zone(m,5,50000,10)['passed'])
    def test_gateway_remote_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'config.json';p.write_text('{"Host":"8.8.8.8","Port":1234,"Clients":1}')
            with self.assertRaises(ValueError):mod.check_gateway_config(p)
    def test_gateway_invalid_port_rejected(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'config.json';p.write_text('{"Host":"127.0.0.1","Port":0,"Clients":1}')
            with self.assertRaises(ValueError):mod.check_gateway_config(p)
    def test_gateway_loopback(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'config.json';p.write_text('{"Host":"127.0.0.1","Port":1234,"Clients":100,"Attempts":2}')
            self.assertEqual(mod.check_gateway_config(p)['Clients'],100)
    def test_gateway_limit(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'config.json';p.write_text('{"Host":"127.0.0.1","Port":1234,"Clients":1001}')
            with self.assertRaises(ValueError):mod.check_gateway_config(p)

if __name__=='__main__':unittest.main()
