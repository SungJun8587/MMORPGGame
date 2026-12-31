-- Permanent per-account serialization inside the authoritative group GameDB.
-- Account credentials stay in AccountDB. Do not delete gate rows during live service.
CREATE TABLE IF NOT EXISTS character_account_gate (
    account_id BIGINT UNSIGNED NOT NULL PRIMARY KEY
) ENGINE=InnoDB;
