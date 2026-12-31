-- Intent inventory only; never use as release authorization.
CREATE TABLE IF NOT EXISTS gateway_account_character_intent (
    account_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    PRIMARY KEY (account_recovery_id,char_id)
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS gateway_zone_account_intent (
    zone_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    account_id BIGINT UNSIGNED NOT NULL,
    PRIMARY KEY (zone_recovery_id)
) ENGINE=InnoDB;
