-- Read-only inventory. Existing rows are NOT proof of orphan ownership.
-- Run against the world database; fence all previous writers before recovery.
SELECT account_id, owner_id FROM world_account_session ORDER BY account_id;
SELECT o.char_id, o.ownership_epoch, o.transfer_id, o.phase,
       v.ownership_epoch AS version_epoch, v.save_revision
FROM player_ownership o
LEFT JOIN player_save_version v ON v.char_id=o.char_id
LEFT JOIN players p ON p.char_id=o.char_id
WHERE o.phase <> 0 OR v.char_id IS NULL OR p.char_id IS NULL
   OR v.ownership_epoch <> o.ownership_epoch
ORDER BY o.char_id;
