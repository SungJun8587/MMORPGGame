-- Read-only evidence, not authorization to release. SQL absence does not prove Redis removal.
SELECT r.recovery_id, r.server_id, r.instance_epoch, r.subject_id AS account_id,
       r.owner_id, r.created_utc, r.recovery_phase, r.sql_released_utc, r.completed_utc,
       CASE WHEN r.redis_lease_token IS NULL THEN 'UNKNOWN' WHEN r.redis_lease_token = '' THEN 'SQL_ONLY' ELSE 'TOKEN_RECORDED' END AS lease_evidence,
       CASE r.recovery_phase WHEN 0 THEN 'PENDING' WHEN 1 THEN 'SQL_RELEASED_REDIS_UNVERIFIED' WHEN 2 THEN 'COMPLETED' ELSE 'UNKNOWN_PHASE' END AS recovery_status,
       CASE WHEN a.account_id IS NULL THEN 'OLD_SQL_OWNER_ABSENT'
            WHEN a.owner_id = r.owner_id THEN 'OLD_SQL_OWNER_PRESENT'
            ELSE 'DIFFERENT_SQL_OWNER' END AS sql_status
FROM gateway_recovery r
LEFT JOIN world_account_session a ON a.account_id = r.subject_id
WHERE r.kind = 1
ORDER BY r.created_utc, r.recovery_id;
