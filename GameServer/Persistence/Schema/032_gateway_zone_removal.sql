SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_recovery ADD COLUMN zone_final_revision BIGINT UNSIGNED NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='zone_final_revision');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_recovery ADD COLUMN zone_removed_utc DATETIME(6) NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='zone_removed_utc');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
