-- CFG12 read-only inventory. Run in each group GameDB after 044.
-- No result authorizes release, epoch advance, guard clearing or channel replay.
SELECT d.group_id,d.channel_id,d.gateway_id,d.server_id,d.instance_epoch,d.instance_id,d.bound_utc,
       CASE WHEN s.server_id IS NULL OR s.group_id<>d.group_id OR s.channel_id<>d.channel_id OR s.gateway_id<>d.gateway_id THEN 'MAPPING_MISMATCH'
            WHEN p.server_id IS NULL OR p.instance_epoch<d.instance_epoch OR (p.instance_epoch=d.instance_epoch AND p.instance_id<>d.instance_id) THEN 'PRODUCER_MISMATCH'
            WHEN p.instance_epoch>d.instance_epoch THEN 'HISTORICAL' ELSE 'CURRENT' END AS scope_status
FROM gateway_diagnostic_run d
LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
LEFT JOIN producer_identity p ON p.server_id=d.server_id
ORDER BY d.group_id,d.channel_id,d.instance_epoch;

SELECT d.group_id,d.channel_id,d.gateway_id,r.recovery_phase,COUNT(*) AS records,
       SUM(CASE WHEN r.world_id<>d.group_id OR r.kind<>1 OR NOT (r.account_exposure <=> 0)
                OR r.redis_lease_token IS NULL OR r.redis_lease_token='' THEN 1 ELSE 0 END) AS invalid_diagnostic_evidence
FROM gateway_recovery r JOIN gateway_diagnostic_run d
  ON d.server_id=r.server_id AND d.instance_epoch=r.instance_epoch AND d.instance_id=r.instance_id
GROUP BY d.group_id,d.channel_id,d.gateway_id,r.recovery_phase;

SELECT w.account_id,w.owner_id,
       CASE WHEN r.recovery_id IS NULL THEN 'NO_EVIDENCE'
            WHEN d.server_id IS NULL THEN 'NOT_DIAGNOSTIC_RUN'
            WHEN r.world_id<>d.group_id OR r.recovery_phase<>0 OR NOT (r.account_exposure <=> 0) THEN 'INCONSISTENT'
            ELSE 'PENDING_DIAGNOSTIC' END AS claim_status,
       d.group_id,d.channel_id,d.gateway_id
FROM world_account_session w
LEFT JOIN gateway_recovery r ON r.recovery_id=w.owner_id AND r.owner_id=w.owner_id AND r.kind=1 AND r.subject_id=w.account_id
LEFT JOIN gateway_diagnostic_run d ON d.server_id=r.server_id AND d.instance_epoch=r.instance_epoch AND d.instance_id=r.instance_id;
