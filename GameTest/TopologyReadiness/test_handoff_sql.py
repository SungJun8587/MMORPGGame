"""SQLite predicate regression only. Does not simulate MySQL, Redis or concurrent writers."""
import sqlite3, pathlib, re, unittest
SQL=re.search(r'Query=@"(.*?)";',pathlib.Path(__file__).with_name('HandoffSql.cs').read_text(encoding='utf-8-sig'),re.S).group(1)
ARGS=dict(group=1,source=1,gateway=101,account=42,char=100,reservation='z')
class Proof(unittest.TestCase):
    def setUp(self):
        self.db=sqlite3.connect(':memory:')
        self.db.create_function('CHAR_LENGTH',1,lambda x:len(x) if x is not None else None)
        self.db.executescript("""
CREATE TABLE gateway_recovery(recovery_id,owner_id,kind,subject_id,world_id,server_id,instance_epoch,instance_id,ownership_epoch,transfer_id,recovery_phase,completed_utc,zone_removed_utc,zone_final_revision,zone_cancel_revision,zone_cancelled_utc,account_exposure,writer_coverage_version,sql_released_utc,redis_lease_token,zone_id,zone_session_id);
CREATE TABLE gateway_recovery_producer_scope(server_id,group_id,channel_id,gateway_id);
CREATE TABLE gateway_zone_account_owner(zone_recovery_id,account_recovery_id);
CREATE TABLE gateway_account_character_intent(account_recovery_id,char_id);
CREATE TABLE gateway_zone_account_intent(zone_recovery_id,account_id);
CREATE TABLE gateway_entry_attempt(zone_recovery_id,account_recovery_id,char_id,dispatch_state);
CREATE TABLE characters(char_id,account_id);
CREATE TABLE players(char_id);
CREATE TABLE player_ownership(char_id,ownership_epoch,transfer_id,phase);
CREATE TABLE player_save_version(char_id,ownership_epoch,save_revision);
CREATE TABLE player_save_payload(char_id,ownership_epoch,save_revision,hash_version);
CREATE TABLE player_final_save_receipt(char_id,ownership_epoch,transfer_id,save_revision,hash_version);
CREATE TABLE player_final_receipt_producer(char_id,ownership_epoch,transfer_id,save_revision,server_id,instance_epoch,instance_id);
CREATE TABLE world_account_session(account_id);
CREATE TABLE player_journal_receipt(char_id);
INSERT INTO gateway_recovery VALUES('z','z',2,100,1,'s',1,'i',5,'t',2,'2026-01-01 01:00:00','2026-01-01 01:00:00',7,NULL,NULL,NULL,NULL,NULL,NULL,1,333);
INSERT INTO gateway_recovery VALUES('a','a',1,42,1,'s',1,'i',0,'0',2,'2026-01-01 01:00:02',NULL,NULL,NULL,NULL,1,1,'2026-01-01 01:00:01','12345678901234567890123456789012',0,NULL);
INSERT INTO gateway_recovery_producer_scope VALUES('s',1,1,101);
INSERT INTO gateway_zone_account_owner VALUES('z','a');
INSERT INTO gateway_account_character_intent VALUES('a',100);
INSERT INTO gateway_zone_account_intent VALUES('z',42);
INSERT INTO gateway_entry_attempt VALUES('z','a',100,1);
INSERT INTO characters VALUES(100,42);
INSERT INTO players VALUES(100);
INSERT INTO player_ownership VALUES(100,5,'t',0);
INSERT INTO player_save_version VALUES(100,5,7);
INSERT INTO player_save_payload VALUES(100,5,7,1);
INSERT INTO player_final_save_receipt VALUES(100,5,'t',7,1);
INSERT INTO player_final_receipt_producer VALUES(100,5,'t',7,'s',1,'i');
""")
    def tearDown(self): self.db.close()
    def count(self,args=ARGS): return self.db.execute(SQL,args).fetchone()[0]
    def test_valid(self): self.assertEqual(self.count(),1)
    def test_rejections(self):
        mutations=[
          "UPDATE gateway_recovery_producer_scope SET channel_id=2",
          "UPDATE gateway_recovery SET zone_removed_utc=NULL WHERE kind=2",
          "UPDATE gateway_recovery SET zone_cancel_revision=7 WHERE kind=2",
          "UPDATE gateway_recovery SET zone_session_id=NULL WHERE kind=2",
          "UPDATE gateway_recovery SET recovery_phase=1 WHERE kind=1",
          "UPDATE gateway_recovery SET sql_released_utc='2026-01-01 00:59:59' WHERE kind=1",
          "UPDATE gateway_recovery SET redis_lease_token=NULL WHERE kind=1",
          "UPDATE gateway_recovery SET writer_coverage_version=NULL WHERE kind=1",
          "UPDATE player_save_version SET save_revision=8",
          "UPDATE player_ownership SET ownership_epoch=6",
          "UPDATE player_ownership SET phase=1",
          "DELETE FROM player_save_payload",
          "DELETE FROM player_final_save_receipt",
          "UPDATE player_final_receipt_producer SET instance_epoch=2",
          "DELETE FROM gateway_zone_account_owner",
          "UPDATE gateway_entry_attempt SET dispatch_state=0",
          "UPDATE characters SET account_id=43",
          "INSERT INTO world_account_session VALUES(42)",
          "INSERT INTO player_journal_receipt VALUES(100)",
          "INSERT INTO gateway_recovery(recovery_id,world_id,kind,subject_id,recovery_phase) VALUES('pending',1,2,100,0)"
        ]
        for mutation in mutations:
            with self.subTest(mutation=mutation):
                self.db.execute('SAVEPOINT scenario')
                self.db.execute(mutation)
                self.assertEqual(self.count(),0)
                self.db.execute('ROLLBACK TO scenario')
                self.db.execute('RELEASE scenario')
    def test_wrong_inputs(self):
        for key,value in [('group',2),('source',2),('gateway',102),('account',43),('char',101),('reservation','other')]:
            with self.subTest(key=key): self.assertEqual(self.count(dict(ARGS,**{key:value})),0)
if __name__=='__main__':unittest.main(verbosity=2)
