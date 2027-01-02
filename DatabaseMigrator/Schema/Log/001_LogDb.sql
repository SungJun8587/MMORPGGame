-- Run explicitly in each dedicated LogDB; never in AccountDB/GameDB.
-- Scope is intentionally not seeded here. Operator must bind singleton identity.
CREATE TABLE IF NOT EXISTS log_scope (
  singleton TINYINT UNSIGNED NOT NULL PRIMARY KEY,
  scope_kind VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  group_id INT NOT NULL,
  schema_version INT NOT NULL,
  CHECK (singleton = 1),
  CHECK ((scope_kind = 'Global' AND group_id = 0) OR (scope_kind = 'Group' AND group_id > 0)),
  CHECK (schema_version = 1)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS log_events (
  event_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
  event_version INT NOT NULL,
  occurred_utc DATETIME(6) NOT NULL,
  category VARCHAR(16) CHARACTER SET ascii NOT NULL,
  event_kind VARCHAR(40) CHARACTER SET ascii NOT NULL,
  result VARCHAR(32) CHARACTER SET ascii NOT NULL,
  server_role VARCHAR(32) CHARACTER SET ascii NOT NULL,
  group_id INT NOT NULL,
  channel_id INT NOT NULL,
  zone_id INT NOT NULL,
  instance_id INT NOT NULL,
  run_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  account_id BIGINT NULL,
  character_id BIGINT NULL,
  session_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
  correlation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
  transport_session_id BIGINT UNSIGNED NULL,
  currency_transaction_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
  currency_id INT NULL,
  currency_delta BIGINT NULL,
  balance_before BIGINT NULL,
  balance_after BIGINT NULL,
  balance_version BIGINT NULL,
  payload JSON NOT NULL,
  payload_hash BINARY(32) NOT NULL,
  ingested_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  INDEX ix_category_time (category, occurred_utc),
  INDEX ix_account_time (account_id, occurred_utc),
  INDEX ix_character_time (character_id, occurred_utc),
  INDEX ix_channel_time (group_id, channel_id, occurred_utc),
  INDEX ix_session (session_id, occurred_utc),
  INDEX ix_correlation (correlation_id),
  INDEX ix_currency_tx (currency_transaction_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS log_file_checkpoints (
  file_id BINARY(32) NOT NULL PRIMARY KEY,
  relative_path VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
  content_hash BINARY(32) NOT NULL,
  total_bytes BIGINT NOT NULL,
  byte_offset BIGINT NOT NULL,
  event_count BIGINT NOT NULL,
  completed BOOLEAN NOT NULL,
  updated_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  CHECK (total_bytes > 0 AND byte_offset BETWEEN 0 AND total_bytes AND event_count >= 0),
  CHECK (completed IN (0, 1) AND completed = (byte_offset = total_bytes))
) ENGINE=InnoDB;

-- After schema creation, run exactly one of these examples (not both).
-- INSERT INTO log_scope VALUES (1, 'Global', 0, 1);
-- INSERT INTO log_scope VALUES (1, 'Group', 1, 1);
