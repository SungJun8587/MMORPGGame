SET @sql = (SELECT IF(COUNT(*) = 0, 'ALTER TABLE gateway_recovery ADD COLUMN writer_coverage_version TINYINT UNSIGNED NULL', 'DO 0') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='gateway_recovery' AND COLUMN_NAME='writer_coverage_version');
PREPARE st FROM @sql;
EXECUTE st;
DEALLOCATE PREPARE st;
