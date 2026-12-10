-- Read-only; run against the world database. Never use these results as release authorization.
SELECT r.recovery_id, r.world_id, r.server_id, r.instance_epoch, r.subject_id AS account_id,
 CASE WHEN a.account_id IS NULL THEN 'NO_SQL_OWNER'
      WHEN a.owner_id=r.owner_id THEN 'EXACT_SQL_OWNER' ELSE 'DIFFERENT_SQL_OWNER' END AS sql_status,
 CASE WHEN r.account_exposure=0 THEN 'NEVER_MARKED' WHEN r.account_exposure=1 THEN 'POSSIBLY_EXPOSED' ELSE 'UNKNOWN' END AS exposure_status,
 CASE WHEN r.redis_lease_token IS NULL THEN 'UNKNOWN' WHEN r.redis_lease_token='' THEN 'SQL_ONLY' ELSE 'TOKEN_RECORDED' END AS lease_evidence
FROM gateway_recovery r LEFT JOIN world_account_session a ON a.account_id=r.subject_id
WHERE r.kind=1 AND r.recovery_phase=0;

SELECT a.account_id, a.owner_id FROM world_account_session a
WHERE NOT EXISTS (SELECT 1 FROM gateway_recovery r WHERE r.kind=1 AND r.recovery_phase=0
 AND r.subject_id=a.account_id AND r.owner_id=a.owner_id);
