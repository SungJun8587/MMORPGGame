-- Unlinked attempts remain unresolved; never infer completion from older entries.
CREATE TABLE IF NOT EXISTS gateway_entry_attempt (
    attempt_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    account_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    zone_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NULL,
    created_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    PRIMARY KEY (attempt_id),
    UNIQUE KEY ux_entry_attempt_zone (zone_recovery_id),
    KEY ix_entry_attempt_account (account_recovery_id)
) ENGINE=InnoDB;
