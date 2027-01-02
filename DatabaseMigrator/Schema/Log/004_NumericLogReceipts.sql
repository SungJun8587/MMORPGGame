-- EL14 additive numeric receipt. Use only the offline migration command.
CREATE TABLE log_numeric_state (
  singleton TINYINT UNSIGNED PRIMARY KEY,
  group_id INT NOT NULL,
  feature_version INT NOT NULL,
  CHECK (singleton = 1 AND group_id >= 0 AND feature_version = 1)
) ENGINE=InnoDB;

CREATE TABLE log_event_receipts (
  log_id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY,
  event_id BINARY(16) NOT NULL UNIQUE,
  payload_hash BINARY(32) NOT NULL,
  group_id INT NOT NULL,
  event_version INT NOT NULL,
  category VARCHAR(16) CHARACTER SET ascii NOT NULL,
  result VARCHAR(32) CHARACTER SET ascii NOT NULL,
  occurred_utc DATETIME(6) NOT NULL,
  log_date DATE NOT NULL,
  created_utc DATETIME(6) NOT NULL,
  account_id BIGINT NULL,
  character_id BIGINT NULL,
  channel_id INT NOT NULL,
  zone_id INT NOT NULL,
  CHECK (log_date = DATE(occurred_utc)),
  INDEX ix_receipt_group_date (group_id, log_date, log_id),
  INDEX ix_receipt_created (created_utc, log_id)
) ENGINE=InnoDB;
