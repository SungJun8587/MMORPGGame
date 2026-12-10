-- MySQL 8; diagnostic only. Run on the authoritative primary, with a read-only account.
-- A clean snapshot does NOT authorize restart, lease deletion or failover.
SET TRANSACTION ISOLATION LEVEL REPEATABLE READ;
START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY;
SELECT DATABASE() AS world_database, UTC_TIMESTAMP(6) AS observed_utc,
 (SELECT COUNT(*) FROM gateway_startup_guard) AS persistent_guard,
 (SELECT COUNT(*) FROM world_account_session) AS account_claims,
 (SELECT COUNT(*) FROM player_ownership WHERE phase <> 0) AS nonreleased_characters,
 (SELECT COUNT(*) FROM player_ownership o LEFT JOIN player_save_version v ON v.char_id=o.char_id LEFT JOIN players p ON p.char_id=o.char_id WHERE v.char_id IS NULL OR p.char_id IS NULL OR v.ownership_epoch<>o.ownership_epoch) AS inconsistent_characters,
 (SELECT COUNT(*) FROM gateway_recovery WHERE recovery_phase<>2) AS incomplete_recovery,
 (SELECT COUNT(*) FROM gateway_recovery r LEFT JOIN producer_identity p ON p.server_id=r.server_id WHERE p.server_id IS NULL OR p.instance_epoch<r.instance_epoch OR (p.instance_epoch=r.instance_epoch AND p.instance_id<>r.instance_id)) AS producer_mismatch;
SELECT r.world_id,r.server_id,r.instance_epoch,r.instance_id,r.kind,r.recovery_phase,COUNT(*) AS records
FROM gateway_recovery r WHERE r.recovery_phase<>2
GROUP BY r.world_id,r.server_id,r.instance_epoch,r.instance_id,r.kind,r.recovery_phase
ORDER BY r.world_id,r.server_id,r.instance_epoch,r.kind,r.recovery_phase;
COMMIT;
