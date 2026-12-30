-- Additive diagnostic provenance. No automatic historical backfill or deletion.
-- One producer epoch can be consumed by exactly one diagnostic start.
CREATE TABLE IF NOT EXISTS gateway_diagnostic_run (
    server_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    instance_epoch BIGINT UNSIGNED NOT NULL,
    instance_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    group_id INT UNSIGNED NOT NULL,
    channel_id INT UNSIGNED NOT NULL,
    gateway_id INT UNSIGNED NOT NULL,
    bound_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    PRIMARY KEY (server_id, instance_epoch),
    UNIQUE KEY uq_gateway_diagnostic_instance (instance_id),
    KEY ix_gateway_diagnostic_scope (group_id, channel_id, gateway_id)
) ENGINE=InnoDB;
