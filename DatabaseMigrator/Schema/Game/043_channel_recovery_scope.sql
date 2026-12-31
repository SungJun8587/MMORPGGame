-- Additive tables. Do NOT replace gateway_startup_guard or automatically clear either guard.
-- A stable producer mapping must be provisioned offline, after verifying historic provenance.
CREATE TABLE IF NOT EXISTS gateway_recovery_producer_scope (
    server_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
    group_id INT UNSIGNED NOT NULL,
    channel_id INT UNSIGNED NOT NULL,
    gateway_id INT UNSIGNED NOT NULL,
    mapped_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    UNIQUE KEY uq_gateway_recovery_scope (group_id, channel_id, gateway_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS gateway_channel_startup_guard (
    group_id INT UNSIGNED NOT NULL,
    channel_id INT UNSIGNED NOT NULL,
    gateway_id INT UNSIGNED NOT NULL,
    owner_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    claimed_at DATETIME(6) NOT NULL,
    PRIMARY KEY (group_id, channel_id)
) ENGINE=InnoDB;
