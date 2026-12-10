-- Exact owner association, never inferred from historical candidate rows.
CREATE TABLE IF NOT EXISTS gateway_zone_account_owner (
    zone_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    account_recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY (zone_recovery_id),
    KEY ix_gateway_zone_account_owner (account_recovery_id)
) ENGINE=InnoDB;
