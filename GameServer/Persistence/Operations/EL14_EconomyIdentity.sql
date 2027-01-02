-- Apply only to the exact GROUP GameDB after EL12_EconomyOutbox.sql.
-- Stop ALL writers, back up, confirm group identity, and bind the singleton manually.
-- Additive tables only. No changes to existing receipt, audit, or equipment rows.
CREATE TABLE IF NOT EXISTS economy_identity_scope (
    singleton TINYINT UNSIGNED PRIMARY KEY,
    group_id INT NOT NULL,
    feature_version INT NOT NULL,
    CHECK (singleton=1 AND group_id>0 AND feature_version=1)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS economy_save_identity (
    group_id INT NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    ownership_epoch BIGINT UNSIGNED NOT NULL,
    save_revision BIGINT UNSIGNED NOT NULL,
    hash_version SMALLINT UNSIGNED NOT NULL,
    payload_hash BINARY(32) NOT NULL,
    ledger_id BIGINT NOT NULL UNIQUE,
    PRIMARY KEY(group_id,char_id,ownership_epoch,save_revision),
    FOREIGN KEY(ledger_id) REFERENCES economy_save_ledger(ledger_id),
    CHECK(group_id>0 AND ownership_epoch>0 AND save_revision>0)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS economy_equipment_registry (
    group_id INT NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    initialized_ledger_id BIGINT NOT NULL,
    PRIMARY KEY(group_id,char_id),
    FOREIGN KEY(initialized_ledger_id) REFERENCES economy_save_ledger(ledger_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS economy_equipment_unit (
    unit_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    group_id INT NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    category TINYINT UNSIGNED NOT NULL,
    slot TINYINT UNSIGNED NOT NULL,
    tier TINYINT UNSIGNED NOT NULL,
    origin TINYINT UNSIGNED NOT NULL,
    created_ledger_id BIGINT NOT NULL,
    retired_ledger_id BIGINT NULL,
    equipped BOOLEAN NOT NULL,
    active_key TINYINT GENERATED ALWAYS AS (IF(retired_ledger_id IS NULL,1,NULL)) STORED,
    UNIQUE KEY uq_active_holding(group_id,char_id,category,slot,tier,active_key),
    INDEX ix_character_history(group_id,char_id,unit_id),
    FOREIGN KEY(group_id,char_id) REFERENCES economy_equipment_registry(group_id,char_id),
    FOREIGN KEY(created_ledger_id) REFERENCES economy_save_ledger(ledger_id),
    FOREIGN KEY(retired_ledger_id) REFERENCES economy_save_ledger(ledger_id),
    CHECK(group_id>0 AND tier BETWEEN 1 AND 6 AND origin IN (1,2)),
    CHECK((category=1 AND slot<5) OR (category=2 AND slot<6)),
    CHECK(equipped IN (0,1) AND (retired_ledger_id IS NULL OR equipped=0))
) ENGINE=InnoDB;

-- Bind only after checking the four tables above AND the existing EL12 scope row.
-- Example for group 1 (replace with actual group; never UPDATE an identity):
-- INSERT INTO economy_identity_scope SELECT 1,group_id,1 FROM economy_audit_scope
-- WHERE singleton=1 AND group_id=1 AND feature_version=1;
