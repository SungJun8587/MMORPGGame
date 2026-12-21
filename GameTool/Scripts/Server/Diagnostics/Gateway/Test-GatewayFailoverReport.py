import unittest
from inspect_gateway_failover_state import parse

class Tests(unittest.TestCase):
    def test_clear_never_authorizes(self):
        r = parse('world\t2026-12-10 00:00:00\t0\t0\t0\t0\t0\t0\n','world')
        self.assertTrue(r['sqlInventoryClear'])
        self.assertFalse(r['failoverAuthorized'])
    def test_pending(self):
        r = parse('world\ttime\t1\t0\t0\t0\t2\t0\n1\ts\t2\ti\t1\t0\t2\n','world')
        self.assertFalse(r['sqlInventoryClear'])
        self.assertEqual(r['recoveryGroups'][0]['records'],2)
    def test_invalid(self):
        for s in ('','other\ttime\t0\t0\t0\t0\t0\t0','world\ttime\t0\t0\t0\t0\t1\t0','world\ttime\t-1\t0\t0\t0\t0\t0'):
            with self.assertRaises(ValueError): parse(s,'world')
if __name__ == '__main__': unittest.main()
