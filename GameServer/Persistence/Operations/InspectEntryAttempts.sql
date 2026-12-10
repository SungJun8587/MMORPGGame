-- Read-only diagnostic; not release authorization.
SELECT e.attempt_id,e.account_recovery_id,e.char_id,e.zone_recovery_id,e.created_utc,e.dispatch_state,
 CASE WHEN e.zone_recovery_id IS NULL AND e.dispatch_state=2 THEN 'CLOSED_BEFORE_DISPATCH'
 WHEN e.zone_recovery_id IS NULL AND e.dispatch_state=0 THEN 'NOT_ARMED'
 WHEN e.zone_recovery_id IS NULL THEN 'UNLINKED'
 WHEN z.recovery_id IS NULL OR l.account_recovery_id IS NULL OR l.account_recovery_id<>e.account_recovery_id OR z.subject_id<>e.char_id OR z.kind<>2 THEN 'INCONSISTENT'
 WHEN z.recovery_phase=2 AND z.completed_utc IS NOT NULL THEN 'COMPLETED_MARKER'
 ELSE 'PENDING' END AS attempt_status
FROM gateway_entry_attempt e
LEFT JOIN gateway_recovery z ON z.recovery_id=e.zone_recovery_id
LEFT JOIN gateway_zone_account_owner l ON l.zone_recovery_id=e.zone_recovery_id
ORDER BY e.created_utc,e.dispatch_state,e.attempt_id;
