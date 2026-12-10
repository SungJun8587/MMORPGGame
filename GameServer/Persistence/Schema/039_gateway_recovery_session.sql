SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_recovery ADD COLUMN zone_session_id BIGINT UNSIGNED NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='zone_session_id');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
