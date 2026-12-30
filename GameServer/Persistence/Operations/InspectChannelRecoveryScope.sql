-- Read-only scope inventory: unmatched/mismatched records remain unclassified.
-- No row in this report authorizes replay, release, or clearing a startup guard.
SELECT r.world_id,
       CASE WHEN s.server_id IS NULL THEN 'UNMAPPED'
            WHEN s.group_id <> r.world_id THEN 'GROUP_MISMATCH'
            ELSE 'MAPPED' END AS scope_status,
       s.group_id, s.channel_id, s.gateway_id, r.kind, r.recovery_phase, COUNT(*) AS records
FROM gateway_recovery r
LEFT JOIN gateway_recovery_producer_scope s ON s.server_id = r.server_id
GROUP BY r.world_id, scope_status, s.group_id, s.channel_id, s.gateway_id, r.kind, r.recovery_phase
ORDER BY r.world_id, s.channel_id, s.gateway_id, r.kind, r.recovery_phase;

SELECT group_id, channel_id, gateway_id, owner_id, claimed_at
FROM gateway_channel_startup_guard
ORDER BY group_id, channel_id;

SELECT COUNT(*) AS unresolved_unclassified
FROM gateway_recovery r LEFT JOIN gateway_recovery_producer_scope s ON s.server_id = r.server_id
WHERE r.recovery_phase <> 2 AND (s.server_id IS NULL OR s.group_id <> r.world_id);
