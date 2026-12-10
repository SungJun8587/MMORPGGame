-- Read-only inventory. An intent is not proof of reservation, removal or orphan status.
SELECT r.recovery_id, r.world_id, r.zone_id, r.zone_generation,
       r.recovery_phase, r.completed_utc,
       CASE WHEN r.recovery_phase=2 AND r.completed_utc IS NOT NULL THEN 'COMPLETION_RECORDED'
            WHEN r.recovery_phase=0 AND r.completed_utc IS NULL THEN 'PENDING'
            ELSE 'INCONSISTENT_PHASE' END AS completion_status,
       r.subject_id AS char_id, r.ownership_epoch AS intended_epoch, r.transfer_id,
       o.ownership_epoch AS actual_epoch, o.transfer_id AS actual_transfer, o.phase AS actual_phase,
       CASE WHEN o.char_id IS NULL THEN 'OWNERSHIP_MISSING'
            WHEN o.ownership_epoch = r.ownership_epoch AND o.transfer_id = r.transfer_id
                 THEN 'EXACT_OWNERSHIP_IDENTITY'
            WHEN o.ownership_epoch < r.ownership_epoch THEN 'INTENT_AHEAD_OF_SQL'
            WHEN o.ownership_epoch > r.ownership_epoch THEN 'NEWER_SQL_EPOCH'
            ELSE 'TRANSFER_MISMATCH' END AS sql_status,
       r.zone_cancel_revision, r.zone_cancelled_utc, r.zone_final_revision, r.zone_removed_utc,
       CASE WHEN r.zone_cancel_revision=0 AND r.zone_cancelled_utc IS NOT NULL
                 AND r.zone_final_revision IS NULL AND r.zone_removed_utc IS NULL THEN 'CANCELLATION_RECORDED'
            WHEN r.zone_final_revision>0 AND r.zone_removed_utc IS NOT NULL
                 AND r.zone_cancel_revision IS NULL AND r.zone_cancelled_utc IS NULL THEN 'FINAL_RECORDED'
            WHEN r.zone_cancel_revision IS NULL AND r.zone_cancelled_utc IS NULL
                 AND r.zone_final_revision IS NULL AND r.zone_removed_utc IS NULL THEN 'NO_PROOF'
            ELSE 'INCONSISTENT_PROOF' END AS removal_status,
       v.ownership_epoch AS save_epoch, v.save_revision,
       CASE WHEN o.char_id IS NULL OR o.ownership_epoch <> r.ownership_epoch OR o.transfer_id <> r.transfer_id
                 THEN 'IDENTITY_UNVERIFIED'
            WHEN v.char_id IS NULL OR v.ownership_epoch <> o.ownership_epoch THEN 'SAVE_VERSION_MISMATCH'
            WHEN o.phase <> 0 THEN 'NOT_RELEASED'
            WHEN v.save_revision = 0 THEN 'RELEASED_REVISION_ZERO'
            WHEN EXISTS (SELECT 1 FROM player_final_save_receipt f
                         WHERE f.char_id=o.char_id AND f.ownership_epoch=o.ownership_epoch
                           AND f.transfer_id=o.transfer_id AND f.save_revision=v.save_revision AND f.hash_version=1)
                 THEN 'EXACT_FINAL_RECEIPT_PRESENT'
            ELSE 'FINAL_RECEIPT_MISSING' END AS receipt_status
FROM gateway_recovery r LEFT JOIN player_ownership o ON o.char_id=r.subject_id
LEFT JOIN player_save_version v ON v.char_id=r.subject_id
WHERE r.kind=2 ORDER BY r.created_utc,r.recovery_id LIMIT 1000;
