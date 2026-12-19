-- One receipt for the latest versioned save per character. Written in the same transaction
-- as player state and player_save_version. Older databases have no proven payload receipt.
CREATE TABLE IF NOT EXISTS player_save_payload (
    char_id BIGINT UNSIGNED NOT NULL,
    ownership_epoch BIGINT UNSIGNED NOT NULL,
    save_revision BIGINT UNSIGNED NOT NULL,
    hash_version SMALLINT UNSIGNED NOT NULL,
    payload_hash BINARY(32) NOT NULL,
    PRIMARY KEY (char_id)
) ENGINE=InnoDB;
