"""Source-contract and independent reference tests; not a C# or MySQL execution."""
from pathlib import Path
import hashlib, sqlite3, unittest, uuid
ROOT=Path(__file__).resolve().parents[2]
def read(p):return (ROOT/p).read_text(encoding='utf-8-sig')
SVC='GameTool/Services/UnifiedEventLogService.cs'
CORE='Library/Core/EventLog/LogArchiveSearch.cs'
class UnifiedSearch(unittest.TestCase):
    def test_readonly_identity_and_query(self):
        s=read(SVC)
        for term in ['OpenReadOnlyAsync(target,ct)','HasNumericProjectionAsync(db,tx,target,ct)','IsolationLevel.RepeatableRead,true,ct',
                     'e.group_id=@group','e.occurred_utc>=@from','e.occurred_utc<@to','e.event_id=@event','e.event_id<@cursorId',
                     'LEFT JOIN log_event_receipts','r.payload_hash=e.payload_hash','r.created_utc=e.ingested_utc','reader.GetUInt64(18)',
                     'cmd.Parameters.AddWithValue','LIMIT @limit','OCTET_LENGTH','MaxPayloadBudget','MaxCandidates=2000','PageSize=32']:
            self.assertIn(term,s)
        self.assertNotIn('OFFSET',s)
        self.assertNotRegex(s,r'(?i)\b(INSERT INTO|DELETE FROM|DROP TABLE|UPDATE log_events)\b')
    def test_validation_and_shared_filter(self):
        s=read(CORE)
        for term in ['MatchStoredEvent','stored.GroupId!=f.GroupId','source.GroupId!=f.GroupId',
                     'FixedTimeEquals(stored.PayloadHash','Create(e,Hex(stored.PayloadHash)','f.Keyword.Length==0',
                     'f.Transaction==null||f.Transaction==tx','stored.LogId==0','old.CreatedUtc!=row.CreatedUtc']:
            self.assertIn(term,s)
        self.assertIn('TimeSpan.FromDays(31)',read(SVC))
        self.assertIn('TimeSpan.FromDays(366)',s)
    def test_cancellation_partial_and_modes(self):
        s=read(SVC);ui=read('GameTool/App/ArchiveLogBrowserDialog.cs')
        for v in ['SearchMode.Archive','SearchMode.Live','SearchMode.Combined','UnifiedEventLogService.SearchAsync','result.LiveSucceeded','result.FailedArchives','errors.Click']:
            self.assertIn(v,ui)
        for v in ['ct.ThrowIfCancellationRequested()','e is not (OperationCanceledException or OutOfMemoryException)','e.GetType().Name','if(live!=null)','if(archives!=null)']:
            self.assertIn(v,s)
        self.assertIn('SetMetadata',read(CORE))
    def test_sqlite_keyset_group_reference(self):
        db=sqlite3.connect(':memory:')
        db.execute('create table events(id text primary key,grp integer,utc integer)')
        db.executemany('insert into events values(?,?,?)',[(f'{i:03d}',1 if i%2 else 2,i//3) for i in range(30)])
        cursor=(999,'zzz');out=[]
        while True:
            rows=db.execute('select utc,id from events where grp=? and (utc<? or (utc=? and id<?)) order by utc desc,id desc limit ?', (1,cursor[0],cursor[0],cursor[1],5)).fetchall()
            if not rows:break
            out.extend(rows);cursor=rows[-1]
        self.assertEqual(len(out),15);self.assertEqual(out,sorted(set(out),reverse=True))
        db.close()
    def test_overlap_identity_reference(self):
        uid=uuid.uuid4();sig=hashlib.sha256(b'canonical').digest();different=hashlib.sha256(b'changed').digest()
        records=[(uid,sig,42,'live'),(uid,sig,None,'jsonl'),(uid,sig,42,'partition')]
        self.assertEqual(len({r[0] for r in records}),1)
        self.assertEqual({r[2] for r in records if r[2] is not None},{42})
        self.assertNotEqual(sig,different)
    def test_top_bound_reference(self):
        rows=[(i,str(i)) for i in range(510)]
        self.assertEqual(sorted(rows,reverse=True)[:500][-1][0],10)
        s=read(CORE);self.assertIn('order.Remove(oldest);rows.Remove(oldest.Id)',s);self.assertIn('rows.Count==MaxResults',s)
if __name__=='__main__':unittest.main()
