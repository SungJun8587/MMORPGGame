-- Read-only inventory. Rows are not proof of an orphan or permission to release.
SELECT r.*, p.instance_epoch AS current_epoch, p.instance_id AS current_instance,
CASE WHEN p.server_id IS NULL THEN 'UNKNOWN_PRODUCER'
     WHEN p.instance_epoch = r.instance_epoch AND p.instance_id = r.instance_id THEN 'CURRENT_IDENTITY'
     WHEN p.instance_epoch > r.instance_epoch THEN 'OLDER_EPOCH'
     ELSE 'IDENTITY_MISMATCH' END AS generation_status
FROM gateway_recovery r LEFT JOIN producer_identity p ON p.server_id=r.server_id
ORDER BY r.server_id,r.instance_epoch,r.recovery_id LIMIT 1000;
SELECT kind, COUNT(*) AS records FROM gateway_recovery GROUP BY kind;
