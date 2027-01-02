-- Read-only query. Set the group and character to investigate; run in that Group LogDB.
-- Distinct evidence for the same stage/version is ambiguous, even if it claims a different base/channel.
SET @group_id = 1;
SET @character_id = 1;
SELECT c.group_id,c.channel_id,c.character_id,c.ownership_epoch,c.base_revision,c.save_revision,
       g.transaction_id,g.ledger_id,c.event_id AS candidate_event_id,g.event_id AS committed_event_id,
       a.action_index,a.correlation_id,a.reason,a.outcome,a.reference_id,
       JSON_EXTRACT(ce.payload,CONCAT('$.Event.SaveReason.Actions[',a.action_index-1,'].Assets')) AS assets
FROM log_save_reason_evidence c
JOIN log_save_reason_evidence g
  ON g.group_id=c.group_id AND g.character_id=c.character_id AND g.ownership_epoch=c.ownership_epoch
 AND g.save_revision=c.save_revision AND g.channel_id=c.channel_id AND g.base_revision=c.base_revision
 AND g.stage=2 AND g.before_hash=c.before_hash AND g.after_hash=c.after_hash
JOIN log_events ce ON ce.event_id=c.event_id
JOIN log_events ge ON ge.event_id=g.event_id
CROSS JOIN JSON_TABLE(ce.payload,'$.Event.SaveReason.Actions[*]' COLUMNS(
  action_index FOR ORDINALITY, correlation_id CHAR(36) PATH '$.CorrelationId',
  reason VARCHAR(40) PATH '$.Reason', outcome VARCHAR(40) PATH '$.Outcome',
  reference_id BIGINT UNSIGNED PATH '$.ReferenceId' NULL ON EMPTY
)) a
JOIN log_scope sc ON sc.singleton=1 AND sc.scope_kind='Group' AND sc.group_id=c.group_id
WHERE c.stage=1 AND c.group_id=@group_id AND c.character_id=@character_id
  AND JSON_EXTRACT(ce.payload,'$.Event.SaveReason.Before')=JSON_EXTRACT(ge.payload,'$.Event.SaveReason.Before')
  AND JSON_EXTRACT(ce.payload,'$.Event.SaveReason.After')=JSON_EXTRACT(ge.payload,'$.Event.SaveReason.After')
  AND NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=c.group_id
      AND x.character_id=c.character_id AND x.ownership_epoch=c.ownership_epoch AND x.save_revision=c.save_revision
      AND x.stage=1 AND x.event_id<>c.event_id)
  AND NOT EXISTS (SELECT 1 FROM log_save_reason_evidence x WHERE x.group_id=g.group_id
      AND x.character_id=g.character_id AND x.ownership_epoch=g.ownership_epoch AND x.save_revision=g.save_revision
      AND x.stage=2 AND x.event_id<>g.event_id)
ORDER BY c.ownership_epoch,c.save_revision,a.action_index;
