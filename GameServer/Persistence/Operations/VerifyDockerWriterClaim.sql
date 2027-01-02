-- Read-only. Run on GameDB01 after all writers are fenced.
-- Set the expected owner from the previously inspected claim.
SET @expected_owner = '4eb50d21362546bb8cebd8cb91fdb46e';
SELECT id, owner_id, claimed_at FROM gateway_startup_guard;
SELECT COUNT(*) AS eligible_sql_inventory_only FROM gateway_startup_guard
                WHERE id=1 AND owner_id=@expected_owner
                AND NOT EXISTS (SELECT 1 FROM world_account_session)
                AND NOT EXISTS (SELECT 1 FROM player_ownership WHERE phase <> 0)
                AND NOT EXISTS (SELECT 1 FROM player_ownership o
                    LEFT JOIN player_save_version v ON v.char_id=o.char_id
                    LEFT JOIN players p ON p.char_id=o.char_id
                    WHERE v.char_id IS NULL OR p.char_id IS NULL
                       OR v.ownership_epoch <> o.ownership_epoch)
                AND NOT EXISTS (SELECT 1 FROM gateway_recovery WHERE recovery_phase <> 2)
                AND NOT EXISTS (SELECT 1 FROM player_journal_receipt)
                AND NOT EXISTS (SELECT 1 FROM gateway_diagnostic_run d
                    LEFT JOIN gateway_recovery_producer_scope s ON s.server_id=d.server_id
                    LEFT JOIN producer_identity p ON p.server_id=d.server_id
                    WHERE s.server_id IS NULL OR s.group_id<>d.group_id
                       OR s.channel_id<>d.channel_id OR s.gateway_id<>d.gateway_id
                       OR p.server_id IS NULL OR p.instance_epoch<d.instance_epoch
                       OR (p.instance_epoch=d.instance_epoch AND p.instance_id<>d.instance_id))
                AND NOT EXISTS (SELECT 1 FROM gateway_channel_startup_guard);
-- 1 means SQL predicates match, NOT authorization to release.
