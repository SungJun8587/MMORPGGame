"""Static source contracts plus executable SQLite relational model (not MySQL integration)."""
import re
import sqlite3
import unittest
import uuid
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
SERVER=ROOT/'GameServer/LogServer'
def read(name): return ((ROOT/'DatabaseMigrator/Schema/Log'/name[4:]) if name.startswith('Sql/') else (SERVER/name)).read_text(encoding='utf-8-sig')
def blocks(file):
    return dict(re.findall(r'CREATE TABLE (?:IF NOT EXISTS )?(\w+_logs(?:_numeric)?) \(\n(.*?)\n\) ENGINE=InnoDB;',read(file),re.S))
class Numeric(unittest.TestCase):
    def test_all_routes_columns(self):
        old=blocks('Sql/002_EconomyLogs.sql')
        new=blocks('Sql/005_NumericEconomyLogs.sql')
        self.assertEqual(len(old),10)
        self.assertEqual(len(new),10)
        mapping=read('NumericProjectionColumns.cs')
        for table,body in old.items():
            cols=lambda b:re.findall(r'^  ([a-z]\w*) ',b,re.M)
            self.assertEqual(cols(new[table+'_numeric']),['log_id','log_date','created_utc']+cols(body)[1:])
            self.assertIn('PRIMARY KEY (log_id, log_date)',new[table+'_numeric'])
            self.assertIn('transaction_id BINARY(16)',new[table+'_numeric'])
            self.assertIn('CHECK (log_date = DATE(occurred_utc))',new[table+'_numeric'])
            self.assertIn('INDEX ix_numeric_group_date (group_id, log_date, occurred_utc, log_id)',new[table+'_numeric'])
            self.assertNotIn('FOREIGN KEY',new[table+'_numeric'])
            self.assertIn('["'+table+'"] = "'+','.join(cols(body)[1:])+'"',mapping)
    def test_receipts_and_atomic_order(self):
        ddl=read('Sql/004_NumericLogReceipts.sql')
        self.assertIn('AUTO_INCREMENT PRIMARY KEY',ddl)
        self.assertIn('event_id BINARY(16) NOT NULL UNIQUE',ddl)
        self.assertIn('created_utc DATETIME(6)',ddl)
        code=read('MySqlLogStore.cs')
        batch=code[code.index('public async Task<bool> CommitAsync'):]
        terms=['BeginTransactionAsync','CheckScopeAsync','NumericReadyAsync','payload conflict','InsertReceiptAsync','InsertEconomyAsync','InsertDetailAsync','UPDATE log_file_checkpoints','CommitAsync(ct)']
        offsets=[batch.index(term) for term in terms]
        self.assertEqual(offsets,sorted(offsets))
    def test_migration_guards(self):
        code=(ROOT/'DatabaseMigrator/LogDb/NumericLogMigration.cs').read_text(encoding='utf-8-sig')
        prep=code[code.index('internal static async Task PrepareAsync'):code.index('internal static async Task ExtendAsync')]
        order=['LogDbPartitionMaintenance.Open','Exists','VerifyLegacyAsync','004_NumericLogReceipts','005_NumericEconomyLogs','PARTITION BY RANGE COLUMNS (log_date)','INSERT INTO log_event_receipts','DetailInsert','VerifyAsync','INSERT INTO log_numeric_state']
        pos=[prep.index(x) for x in order]
        self.assertEqual(pos,sorted(pos))
        self.assertIn('e.ingested_utc',read('NumericLogProjection.cs'))
        self.assertIn('UNHEX(REPLACE(e.event_id',read('NumericLogProjection.cs'))
        self.assertIn('REORGANIZE PARTITION p_future',read('NumericPartitionPolicy.cs'))
        self.assertIn('NumericPartitionPolicy.Plan',code)
        self.assertNotRegex(code,r'(?i)\b(?:DROP TABLE|TRUNCATE|DELETE FROM)\b')
    def test_numeric_ui(self):
        dash=(ROOT/'GameTool/Services/EconomyDashboardService.cs').read_text(encoding='utf-8-sig')
        browser=(ROOT/'GameTool/Services/EventLogBrowserService.cs').read_text(encoding='utf-8-sig')
        for token in ['{route.Table}_numeric','e.log_id=p.log_id','p.log_date>=DATE(@from)','BIN_TO_UUID(p.transaction_id,0)','e.event_version=2']:
            self.assertIn(token,dash)
        self.assertIn('r.log_id,DATE_FORMAT(r.created_utc',browser)
        self.assertIn('DATE_FORMAT(e.ingested_utc',browser)
    def test_replay_conflict_and_checkpoint_relational_model(self):
        db=sqlite3.connect(':memory:')
        db.executescript("""
        CREATE TABLE receipt(log_id INTEGER PRIMARY KEY AUTOINCREMENT,event_id BLOB UNIQUE NOT NULL,hash BLOB NOT NULL,group_id INTEGER NOT NULL,occurred TEXT NOT NULL,created TEXT NOT NULL);
        CREATE TABLE detail(log_id INTEGER,log_date TEXT,tx BLOB,delta INTEGER,PRIMARY KEY(log_id,log_date));
        CREATE TABLE checkpoint(id INTEGER PRIMARY KEY,pos INTEGER);
        INSERT INTO checkpoint VALUES(1,0);
        """)
        event=uuid.UUID('00112233-4455-6677-8899-aabbccddeeff').bytes
        tx=uuid.UUID('01234567-89ab-cdef-0123-456789abcdef').bytes
        def collect(event,hash,delta,pos,fail=False):
            with db:
                db.execute("INSERT OR IGNORE INTO receipt(event_id,hash,group_id,occurred,created) VALUES(?,?,1,'2027-01-01 23:59:59.999999','2027-01-02 00:01:01.123456')",(event,hash))
                logid,h,group,occurred=db.execute('SELECT log_id,hash,group_id,occurred FROM receipt WHERE event_id=?',(event,)).fetchone()
                if h!=hash or group!=1: raise ValueError('conflict')
                db.execute('INSERT OR IGNORE INTO detail VALUES(?,?,?,?)',(logid,occurred[:10],tx,delta))
                if db.execute('SELECT tx,delta FROM detail WHERE log_id=? AND log_date=?',(logid,occurred[:10])).fetchone()!=(tx,delta):raise ValueError('detail conflict')
                if fail:raise ValueError('rollback')
                db.execute('UPDATE checkpoint SET pos=? WHERE id=1',(pos,))
                return logid
        first=collect(event,b'a',100,1)
        self.assertEqual(collect(event,b'a',100,2),first)
        self.assertEqual(db.execute('SELECT count(*),sum(delta) FROM detail').fetchone(),(1,100))
        for h,d in [(b'b',100),(b'a',101)]:
            with self.assertRaises(ValueError):collect(event,h,d,3)
        with self.assertRaises(ValueError):collect(uuid.uuid4().bytes,b'a',50,4,True)
        self.assertEqual(db.execute('SELECT pos FROM checkpoint').fetchone()[0],2)
        self.assertEqual(db.execute('SELECT count(*) FROM receipt').fetchone()[0],1)
        self.assertEqual(db.execute('SELECT log_date FROM detail').fetchone()[0],'2027-01-01')
        self.assertEqual(db.execute('SELECT hex(event_id),created FROM receipt').fetchone(),('00112233445566778899AABBCCDDEEFF','2027-01-02 00:01:01.123456'))
if __name__=='__main__':unittest.main(verbosity=2)
