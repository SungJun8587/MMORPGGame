"""SQL-source contracts and executable relational/coverage reference model.
Not a C# build or a MySQL throughput benchmark.
"""
from pathlib import Path
import datetime as dt
import re
import sqlite3
import unittest
ROOT=Path(__file__).resolve().parents[2]
SERVER=ROOT/'GameServer/LogServer'
def read(name):return (SERVER/name).read_text(encoding='utf-8-sig')
class BatchPerformance(unittest.TestCase):
    def test_batch_sql_mapping_and_bounds(self):
        code=read('MySqlBatchWriter.cs')
        old=read('MySqlLogStore.cs')
        cols=re.search(r'RawColumns="([^"]+)"',code).group(1).split(',')
        original=re.search(r'INSERT INTO log_events\(([^)]+)\)',old).group(1)
        self.assertEqual(cols,[c.strip() for c in original.split(',')])
        self.assertEqual(len(cols),25)
        self.assertIn('MaxRows=128',code)
        self.assertIn('ApproximateByteBudget=512*1024',code)
        self.assertIn('2L*row.Payload.Length+1024',code)
        self.assertIn('cmd.Parameters.AddWithValue',code)
        self.assertIn('NumericProjectionColumns.Details.ContainsKey(table)',code)
        self.assertIn('OrderBy(x=>x.Envelope.Event.EventId.ToString("D"),StringComparer.Ordinal)',code)
    def test_transaction_boundary_and_strict_marker(self):
        store=read('MySqlLogStore.cs')
        code=read('MySqlBatchWriter.cs')
        batch=store[store.index('public async Task<bool> CommitAsync'):]
        terms=['BeginTransactionAsync','NumericReadyAsync','ReadCheckpointAsync','EventLogFormat.ValidateEnvelope','UniqueRows','WriteAsync','await IndexSaveReasonAsync','UPDATE log_file_checkpoints','await tx.CommitAsync','ReportBatchMetrics']
        pos=[batch.index(t) for t in terms]
        self.assertEqual(pos,sorted(pos))
        self.assertIn('RequireNumericProjection&&!ready',store)
        self.assertIn('if(options.UseBatchWrites)',store)
        self.assertNotIn('CommitAsync(',code)
        self.assertNotIn('BeginTransaction',code)
        self.assertIn('FOR UPDATE',code)
        self.assertIn('expected.Remove(id,out var hash)',code)
        self.assertIn('expected.Count!=0',code)
        order=['await InsertAsync(db,tx,"log_events"','await VerifyRawAsync','await NumericLogProjection.InsertReceiptBatchAsync','await InsertAsync(db,tx,route.Key','await NumericLogProjection.InsertDetailBatchAsync']
        positions=[code.index(x) for x in order]
        self.assertEqual(positions,sorted(positions))
    def test_numeric_batch_contract(self):
        code=read('NumericLogProjection.cs')
        self.assertIn('ReceiptMatch',code)
        self.assertIn('DetailVerified(table,false)',code)
        self.assertGreaterEqual(code.count('!=ids.Length'),2)
        self.assertIn('ON DUPLICATE KEY UPDATE event_id=VALUES(event_id)',code)
        self.assertIn('ON DUPLICATE KEY UPDATE log_id=VALUES(log_id)',code)
        self.assertIn('WHERE p.event_id IN ({list})',code)
    def test_coverage_controls_and_explain(self):
        policy=read('NumericPartitionPolicy.cs')
        code=(ROOT/'DatabaseMigrator/LogDb/NumericLogMigration.cs').read_text(encoding='utf-8-sig')
        program=(ROOT/'DatabaseMigrator/LogDb/LogDbCommands.Dispatch.cs').read_text(encoding='utf-8-sig')
        self.assertIn('today.AddDays(dailyAhead+1)',policy)
        self.assertIn('AddMonths(monthlyAhead+1)',policy)
        self.assertIn('if(end<=current)return null',policy)
        self.assertIn('REORGANIZE PARTITION p_future',policy)
        self.assertNotRegex(policy,r'(?i)DROP|TRUNCATE|DELETE FROM')
        self.assertIn('Open(opt,ct,!apply)',code)
        self.assertIn('Open(opt,ct,true)',code)
        self.assertIn('EXPLAIN SELECT',code)
        self.assertIn('p.log_date>=@from AND p.log_date<@end',code)
        dashboard=(ROOT/'GameTool/Services/EconomyDashboardService.cs').read_text(encoding='utf-8-sig')
        self.assertIn('p.log_date<=DATE(DATE_SUB(@to, INTERVAL 1 MICROSECOND))',dashboard)
        self.assertIn('"--ensure-numeric-coverage"=>args.Length==6&&args[4]=="--apply"&&args[5]=="--offline"',program)
    def test_chunk_reference_and_estimated_statement_count(self):
        def chunks(sizes):
            group=[];used=0
            for size in sizes:
                cost=size*2+1024
                if group and (len(group)>=128 or used+cost>512*1024):
                    yield group;group=[];used=0
                group.append(size);used+=cost
            if group:yield group
        self.assertEqual([len(x) for x in chunks([1024]*200)],[128,72])
        self.assertEqual([len(x) for x in chunks([1024,600000,1024])],[1,1,1])
        for group in chunks([65536]*200):
            self.assertLessEqual(sum(x*2+1024 for x in group),512*1024)
        # 200 Gold events, 2 raw + 2 receipt + 1 legacy detail + 2 numeric detail.
        # Excludes transaction/checkpoint/marker and assumes 1 KiB payload per event.
        self.assertEqual(200*7,1400)
        self.assertEqual(len(list(chunks([1024]*200)))*7,14)
    def test_relational_batch_rollback_and_replay(self):
        db=sqlite3.connect(':memory:')
        db.executescript("""
        CREATE TABLE events(id TEXT PRIMARY KEY,hash BLOB,grp INTEGER);
        CREATE TABLE receipts(logid INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT UNIQUE,hash BLOB);
        CREATE TABLE gold(id TEXT PRIMARY KEY,delta INTEGER);
        CREATE TABLE numeric(logid INTEGER PRIMARY KEY,delta INTEGER);
        CREATE TABLE checkpoint(pos INTEGER);
        INSERT INTO checkpoint VALUES(0);
        """)
        def write(rows,pos,fail=False):
            unique={}
            for event,h,grp,delta in rows:
                if event in unique and unique[event]!=(h,grp,delta):raise ValueError('in-batch conflict')
                if grp!=1:raise ValueError('group')
                unique[event]=(h,grp,delta)
            with db:
                db.executemany('INSERT OR IGNORE INTO events VALUES(?,?,?)',[(e,h,g) for e,(h,g,d) in unique.items()])
                for e,(h,g,d) in unique.items():
                    if db.execute('SELECT hash,grp FROM events WHERE id=?',(e,)).fetchone()!=(h,g):raise ValueError('hash')
                db.executemany('INSERT OR IGNORE INTO receipts(id,hash) VALUES(?,?)',[(e,h) for e,(h,g,d) in unique.items()])
                db.executemany('INSERT OR IGNORE INTO gold VALUES(?,?)',[(e,d) for e,(h,g,d) in unique.items()])
                db.executemany('INSERT OR IGNORE INTO numeric VALUES((SELECT logid FROM receipts WHERE id=?),?)',[(e,d) for e,(h,g,d) in unique.items()])
                if fail:raise ValueError('injected')
                db.execute('UPDATE checkpoint SET pos=?',(pos,))
        rows=[('a',b'a',1,100),('b',b'b',1,-10)]
        write(rows,2);first=db.execute('SELECT logid,id FROM receipts ORDER BY id').fetchall()
        write(rows+[rows[0]],5)
        self.assertEqual(first,db.execute('SELECT logid,id FROM receipts ORDER BY id').fetchall())
        self.assertEqual(db.execute('SELECT sum(delta) FROM numeric').fetchone()[0],90)
        for incoming in [[('a',b'x',1,100),('c',b'c',1,1)],[('c',b'c',1,1),('c',b'x',1,1)],[('c',b'c',2,1)]]:
            with self.assertRaises(ValueError):write(incoming,6)
        with self.assertRaises(ValueError):write([('c',b'c',1,500)],6,True)
        self.assertEqual(db.execute('SELECT pos FROM checkpoint').fetchone()[0],5)
        self.assertEqual(db.execute('SELECT count(*) FROM events').fetchone()[0],2)
        self.assertEqual(db.execute('SELECT count(*) FROM receipts').fetchone()[0],2)
    def test_coverage_calendar_reference(self):
        today=dt.date(2028,2,28)
        self.assertEqual(today+dt.timedelta(days=3),dt.date(2028,3,2))
        def month_target(day,ahead):
            n=day.year*12+day.month-1+ahead+1
            return dt.date(n//12,n%12+1,1)
        self.assertEqual(month_target(today,3),dt.date(2028,6,1))
        self.assertEqual(month_target(dt.date(2027,12,31),2),dt.date(2028,3,1))
if __name__=='__main__':unittest.main(verbosity=2)
