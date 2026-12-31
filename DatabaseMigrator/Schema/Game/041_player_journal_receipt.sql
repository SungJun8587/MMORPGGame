-- One receipt per unacknowledged journal operation (not a character version).
-- Insert with the player state/ownership transaction; delete only after disk ACK.
-- Orphans after crash/cleanup failure are intentionally retained.
CREATE TABLE IF NOT EXISTS player_journal_receipt (
    operation_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    char_id BIGINT UNSIGNED NOT NULL,
    hash_version SMALLINT UNSIGNED NOT NULL,
    payload_hash BINARY(32) NOT NULL,
    committed_at TIMESTAMP(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
    PRIMARY KEY (operation_id),
    KEY idx_player_journal_receipt_char (char_id)
) ENGINE=InnoDB;
