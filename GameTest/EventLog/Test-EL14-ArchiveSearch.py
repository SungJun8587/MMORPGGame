"""Archive search source contract + independent gzip/JSON/dedup reference, not C# execution."""
from pathlib import Path
import gzip, hashlib, json, unittest, uuid
ROOT=Path(__file__).resolve().parents[2]
def read(path): return (ROOT/path).read_text(encoding='utf-8-sig')
def sha(value): return hashlib.sha256(value).hexdigest().upper()
class ArchiveSearch(unittest.TestCase):
    def test_wire_and_scope(self):
        s=read('Library/Core/EventLog/LogArchiveSearch.cs')
        for token in ['m.Version!=1','AuditIdentity(m)','m.GroupId!=f.GroupId','m.Database!=f.Database',
                      'FileAttributes.ReparsePoint','RelativePath(root','m.Partition!="p"','from.AddDays(1)','from.AddMonths(1)',
                      'canonical.jsonl.gz','receipt.jsonl.gz','legacy.jsonl.gz','numeric.jsonl.gz','bigEndian:true','Duplicate JSON key']:
            self.assertIn(token,s)
    def test_stream_stages_before_publication(self):
        s=read('Library/Core/EventLog/LogArchiveSearch.cs')
        for token in ['SHA256.HashDataAsync','GZipStream','sha.AppendData','bytes>file.PlainBytes','rows!=file.Rows','MaxLine','ct.ThrowIfCancellationRequested','Canonical payload hash mismatch','Receipt mismatch']:
            self.assertIn(token,s)
        self.assertLess(s.index('await ReadDataAsync(entry.Directory,data,null,ct)'),s.index('foreach(var row in local.Snapshot())all.Add(row)'))
        self.assertNotIn('FileMode.Create',s)
        self.assertNotIn('File.Delete(',s)
    def test_ui_integration_and_bound(self):
        s=read('GameTool/App/ArchiveLogBrowserDialog.cs')
        self.assertIn('Task.Run(()=>UnifiedEventLogService.SearchAsync',s)
        self.assertIn('running?.Cancel()',s)
        self.assertIn('TimeSpan.FromMinutes(5)',s)
        self.assertIn('ClearResults();status.Text="취소',s)
        self.assertIn('new ArchiveLogBrowserDialog',read('GameTool/App/EventLogBrowserDialog.cs'))
        self.assertIn('MaxResults=500, MaxArchives=32',read('Library/Core/EventLog/LogArchiveSearch.cs'))
    def test_gzip_row_reference(self):
        raw='{"EventId":"1","Reason":"골드 획득"}\n{"EventId":"2"}\n'.encode()
        compressed=gzip.compress(raw,mtime=0)
        self.assertEqual(sha(gzip.decompress(compressed)),sha(raw))
        self.assertEqual(len(gzip.decompress(compressed).splitlines()),2)
        self.assertNotEqual(sha(compressed+b'extra'),sha(compressed))
        self.assertNotEqual(sha(raw[:-1]),sha(raw))
    def test_event_identity_reference(self):
        eid=uuid.UUID('01020304-0506-0708-090a-0b0c0d0e0f10')
        self.assertEqual(uuid.UUID(bytes=eid.bytes),eid)
        first=json.dumps({'EventId':str(eid),'Delta':5},separators=(',',':')).encode()
        second=json.dumps({'EventId':str(eid),'Delta':6},separators=(',',':')).encode()
        seen={eid:sha(first)}
        self.assertEqual(seen[eid],sha(first))
        self.assertNotEqual(seen[eid],sha(second))
if __name__=='__main__': unittest.main()
