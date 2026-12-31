SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_recovery ADD COLUMN account_exposure TINYINT UNSIGNED NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='account_exposure');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
