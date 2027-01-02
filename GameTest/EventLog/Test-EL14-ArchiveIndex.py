"""Index contract and independent Bloom/fingerprint reference tests (not C# execution)."""
from pathlib import Path
import hashlib, struct, unittest, uuid
ROOT=Path(__file__).resolve().parents[2]
def read(p):return (ROOT/p).read_text(encoding='utf-8-sig')
INDEX='Library/Core/EventLog/LogArchiveIndex.cs'
CORE='Library/Core/EventLog/LogArchiveSearch.cs'
N=64*1024
def positions(data):
    a,step=struct.unpack('<II',hashlib.sha256(data).digest()[:8])
    return [((a+i*(step|1))&0xffffffff)&(N*8-1) for i in range(5)]
def add(bits,key):
    for b in positions(key):bits[b>>3]|=1<<(b&7)
def maybe(bits,key):
    return all(bits[b>>3]&(1<<(b&7)) for b in positions(key))
class ArchiveIndex(unittest.TestCase):
    def test_bloom_reference_no_false_negatives(self):
        bits=bytearray(N)
        keys=[struct.pack('<q',i) for i in range(10000)]
        for key in keys:add(bits,key)
        self.assertTrue(all(maybe(bits,key) for key in keys))
        self.assertFalse(maybe(bits,struct.pack('<q',99999999)))
        saturated=bytearray(b'\xff'*N)
        self.assertTrue(maybe(saturated,b'anything')) # safe fallback
    def test_guid_and_scope_reference(self):
        uid=uuid.UUID('01020304-0506-0708-090a-0b0c0d0e0f10')
        bits=bytearray(N);add(bits,uid.bytes_le)
        self.assertTrue(maybe(bits,uid.bytes_le))
        self.assertNotEqual(hashlib.sha256(b'/a/Group01/file').digest(),hashlib.sha256(b'/a/Group02/file').digest())
    def test_checksum_and_manifest_revision_reference(self):
        old=hashlib.sha256(b'manifest A').digest();new=hashlib.sha256(b'manifest B').digest()
        body=b'ELIX'+struct.pack('<i',1)+old+bytes(32)+struct.pack('<qqq',1,10,10)+bytes(N*7)
        packet=body+hashlib.sha256(body).digest()
        self.assertEqual(len(packet),458880)
        self.assertEqual(hashlib.sha256(packet[:-32]).digest(),packet[-32:])
        changed=bytearray(packet);changed[100]^=1
        self.assertNotEqual(hashlib.sha256(changed[:-32]).digest(),changed[-32:])
        self.assertNotEqual(old,new)
    def test_conservative_filter_and_format(self):
        s=read(INDEX)
        for token in ['FieldBytes=64*1024','Fields=7','Probes=5','count!=0&&last>=f.FromUtc.Ticks&&first<f.ToUtc.Ticks',
                      'Field.Account','Field.Character','Field.Channel','Field.Event','Field.Transaction','Field.Correlation','Field.Category',
                      'EventTransaction(e)','SHA256.HashData(data,hash)','ManifestKey(m)','PathKey(directory)','CheckCount(m)','FixedTimeEquals']:
            self.assertIn(token,s)
        self.assertNotIn('f.Keyword',s)
    def test_atomic_and_separate_scope(self):
        s=read(INDEX)
        for token in ['Within(archiveRoot,cacheRoot)','FileAttributes.ReparsePoint','PlainAncestors(dir)','Path.Combine(cacheRoot,scope,m.Database)',
                      'MaxFilesPerScope=1000','FileMode.CreateNew','stream.Flush(true)','File.Move(temp,path,true)','ct.ThrowIfCancellationRequested()']:
            self.assertIn(token,s)
        self.assertLess(s.index('stream.Flush(true)'),s.index('File.Move(temp,path,true)'))
    def test_verified_before_skip_or_publish(self):
        s=read(CORE)
        self.assertLess(s.index('await VerifyCompressedAsync(entry.Directory,m,ct)'),s.index('if(!indexOnly)pruned++'))
        self.assertLess(s.index('await ReadDataAsync(entry.Directory,data,null,ct)'),s.index('builder.TrySave'))
        self.assertIn('if(invalid)rejected++',s)
        self.assertIn('else builder=new LogArchiveIndex()',s)
        self.assertEqual(s.count('builder?.Observe(e)'),2)
        self.assertIn('else writeFailed++',s)
    def test_ui_and_unified_wiring(self):
        ui=read('GameTool/App/ArchiveLogBrowserDialog.cs');svc=read('GameTool/Services/UnifiedEventLogService.cs')
        for token in ['인덱스 사용/자동 생성','선택 인덱스 갱신','indexOnly:true','indexRoot:cache','IndexText(result.Index)','stats.WriteFailed']:
            self.assertIn(token,ui)
        self.assertIn('LogArchiveSearch.SearchAsync(root!,selection,filter,ct,indexRoot)',svc)
        self.assertIn('archives?.Index',svc)
if __name__=='__main__':unittest.main()
