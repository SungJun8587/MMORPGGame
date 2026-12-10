-- Idempotent additive migration. 0=pending, 1=SQL released (Redis unverified).
SET @sql = (SELECT IF(COUNT(*) = 0,
    'ALTER TABLE gateway_recovery ADD COLUMN recovery_phase TINYINT UNSIGNED NOT NULL DEFAULT 0', 'DO 0')
    FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='recovery_phase');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
SET @sql = (SELECT IF(COUNT(*) = 0,
    'ALTER TABLE gateway_recovery ADD COLUMN sql_released_utc DATETIME(6) NULL', 'DO 0')
    FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='sql_released_utc');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
