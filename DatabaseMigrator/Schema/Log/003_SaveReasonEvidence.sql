-- Group LogDB only. Existing v1-v4 storage is not modified.
CREATE TABLE IF NOT EXISTS log_save_reason_evidence (
  event_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
  group_id INT NOT NULL, channel_id INT NOT NULL, character_id BIGINT NOT NULL,
  ownership_epoch BIGINT UNSIGNED NOT NULL, base_revision BIGINT UNSIGNED NOT NULL,
  save_revision BIGINT UNSIGNED NOT NULL, stage TINYINT UNSIGNED NOT NULL,
  before_hash BINARY(32) NOT NULL, after_hash BINARY(32) NOT NULL,
  transaction_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
  ledger_id BIGINT NULL,
  INDEX ix_save_reason_window(group_id,character_id,ownership_epoch,save_revision,stage,channel_id,base_revision),
  INDEX ix_save_reason_tx(transaction_id),
  CONSTRAINT fk_save_reason_event FOREIGN KEY(event_id) REFERENCES log_events(event_id),
  CHECK(group_id > 0 AND channel_id > 0 AND character_id > 0 AND ownership_epoch > 0
    AND base_revision > 0 AND save_revision > base_revision),
  CHECK((stage=1 AND transaction_id IS NULL AND ledger_id IS NULL) OR
    (stage=2 AND transaction_id IS NOT NULL AND ledger_id IS NOT NULL AND ledger_id > 0))
) ENGINE=InnoDB;
