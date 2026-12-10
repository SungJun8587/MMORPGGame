-- Historical association only, not release authorization.
SELECT z.recovery_id AS reservation_id, l.account_recovery_id, a.subject_id AS account_id,
       z.subject_id AS char_id, z.recovery_phase, z.completed_utc,
       CASE WHEN l.account_recovery_id IS NULL THEN 'UNLINKED'
            WHEN a.recovery_id IS NULL OR c.char_id IS NULL OR za.account_id IS NULL THEN 'INCONSISTENT'
            ELSE 'EXACT_LINK_PRESENT' END AS correlation
FROM gateway_recovery z
LEFT JOIN gateway_zone_account_owner l ON l.zone_recovery_id=z.recovery_id
LEFT JOIN gateway_recovery a ON a.recovery_id=l.account_recovery_id AND a.kind=1
 AND a.owner_id=a.recovery_id AND a.world_id=z.world_id AND a.server_id=z.server_id
 AND a.instance_epoch=z.instance_epoch AND a.instance_id=z.instance_id
LEFT JOIN gateway_account_character_intent c ON c.account_recovery_id=a.recovery_id AND c.char_id=z.subject_id
LEFT JOIN gateway_zone_account_intent za ON za.zone_recovery_id=z.recovery_id AND za.account_id=a.subject_id
WHERE z.kind=2 ORDER BY z.created_utc DESC LIMIT 1000;
