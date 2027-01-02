-- READ ONLY. Run in a verified group GameDB; choose the explicit group and character.
SET @group_id = 1;
SET @char_id = 123;
SELECT * FROM economy_audit_scope;
SELECT * FROM economy_identity_scope;
SELECT u.unit_id,u.group_id,u.char_id,u.category,u.slot,u.tier,u.origin,u.equipped,
       l.transaction_id AS created_transaction,l.occurred_utc AS created_observed_utc,
       r.transaction_id AS retired_transaction,r.occurred_utc AS retired_observed_utc
FROM economy_equipment_unit u
JOIN economy_save_ledger l ON l.ledger_id=u.created_ledger_id
LEFT JOIN economy_save_ledger r ON r.ledger_id=u.retired_ledger_id
WHERE u.group_id=@group_id AND u.char_id=@char_id
ORDER BY u.unit_id DESC LIMIT 500;

SELECT s.ownership_epoch,s.save_revision,s.hash_version,HEX(s.payload_hash) AS payload_hash,
       l.transaction_id,l.ledger_id,l.channel_id,l.journal_operation_id,l.occurred_utc
FROM economy_save_identity s JOIN economy_save_ledger l ON l.ledger_id=s.ledger_id
WHERE s.group_id=@group_id AND s.char_id=@char_id
ORDER BY s.ownership_epoch DESC,s.save_revision DESC LIMIT 500;
