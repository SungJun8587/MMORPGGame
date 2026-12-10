SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_entry_attempt ADD COLUMN dispatch_state TINYINT UNSIGNED NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_entry_attempt' AND COLUMN_NAME='dispatch_state');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
