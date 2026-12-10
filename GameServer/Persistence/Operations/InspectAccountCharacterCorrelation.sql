-- Candidate associations only. Account ID and character ID do not prove common owner.
SELECT a.recovery_id AS account_owner, a.subject_id AS account_id,
       c.char_id, a.account_exposure, a.recovery_phase,
       z.recovery_id AS candidate_reservation, z.zone_generation,
       z.ownership_epoch, z.transfer_id, z.zone_final_revision, z.zone_removed_utc
FROM gateway_recovery a
JOIN gateway_account_character_intent c ON c.account_recovery_id=a.recovery_id
LEFT JOIN gateway_zone_account_intent za ON za.account_id=a.subject_id
LEFT JOIN gateway_recovery z ON z.recovery_id=za.zone_recovery_id AND z.kind=2
 AND z.subject_id=c.char_id AND z.world_id=a.world_id
WHERE a.kind=1 ORDER BY a.created_utc DESC LIMIT 1000;
