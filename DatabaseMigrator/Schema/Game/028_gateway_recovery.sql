-- Evidence registry only. A row is not authorization to release ownership.
CREATE TABLE IF NOT EXISTS gateway_recovery (
    recovery_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL PRIMARY KEY,
    server_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    instance_epoch BIGINT UNSIGNED NOT NULL,
    instance_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    kind TINYINT UNSIGNED NOT NULL,
    subject_id BIGINT UNSIGNED NOT NULL,
    owner_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    world_id INT UNSIGNED NOT NULL,
    zone_id INT UNSIGNED NOT NULL,
    zone_generation CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    ownership_epoch BIGINT UNSIGNED NOT NULL,
    transfer_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    created_utc DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    KEY ix_gateway_recovery_producer (server_id, instance_epoch, recovery_id),
    KEY ix_gateway_recovery_subject (kind, subject_id)
) ENGINE=InnoDB;
