-- Apply ONLY to an explicitly selected, backed-up GROUP GameDB, with writers stopped.
-- Additive extension: does not change the existing DatabaseMigrator schema_version history.
-- DBA must bind the exact group once after validating the database identity.
CREATE TABLE IF NOT EXISTS economy_audit_scope (
    singleton TINYINT UNSIGNED NOT NULL PRIMARY KEY,
    group_id INT NOT NULL,
    feature_version INT NOT NULL,
    CHECK (singleton=1 AND group_id>0 AND feature_version=1)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS economy_save_ledger (
    ledger_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    transaction_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL UNIQUE,
    group_id INT NOT NULL,
    channel_id INT NOT NULL,
    account_id BIGINT UNSIGNED NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    ownership_epoch BIGINT UNSIGNED NOT NULL,
    save_revision BIGINT UNSIGNED NOT NULL,
    journal_operation_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NULL,
    occurred_utc DATETIME(6) NOT NULL,
    asset_changes JSON NOT NULL,
    equipment_before JSON NULL,
    equipment_after JSON NULL,
    INDEX ix_character_ledger(char_id,ledger_id),
    INDEX ix_journal(journal_operation_id),
    CHECK (group_id>0 AND channel_id>0)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS economy_event_outbox (
    outbox_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    ledger_id BIGINT NOT NULL,
    event_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL UNIQUE,
    payload LONGBLOB NOT NULL,
    payload_hash BINARY(32) NOT NULL,
    published_utc DATETIME(6) NULL,
    FOREIGN KEY (ledger_id) REFERENCES economy_save_ledger(ledger_id),
    INDEX ix_pending(published_utc,outbox_id)
) ENGINE=InnoDB;

-- Example only (execute separately with the real group ID after checking target DB):
-- INSERT INTO economy_audit_scope(singleton,group_id,feature_version) VALUES(1,1,1);
-- Never update an existing identity to another group.
