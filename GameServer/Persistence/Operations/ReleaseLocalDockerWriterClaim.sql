-- Local development only. Keep ALL game writers stopped and prevent starts.
-- Run RecoveryStatus immediately before this script. Do not run in production.
-- Set the confirmation to 1 only while the operator holds exclusive offline access.
USE `GameDB01`;
SET @offline_confirmed = 1;
SET @expected_owner = '4eb50d21362546bb8cebd8cb91fdb46e';
START TRANSACTION;
DELETE FROM gateway_startup_guard
                WHERE id=1 AND owner_id=@expected_owner
                AND @offline_confirmed = 1 AND DATABASE() = 'GameDB01'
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
SET @released = ROW_COUNT();
COMMIT;
SELECT @released AS released_claims;
SELECT id, owner_id, claimed_at FROM gateway_startup_guard;
