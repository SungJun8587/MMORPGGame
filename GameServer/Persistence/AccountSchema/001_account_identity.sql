-- Apply on AccountDB only (manual reviewed migration).
CREATE TABLE IF NOT EXISTS accounts (
    account_id     BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
    name           VARCHAR(32)     CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,   -- 소문자로 정규화한 로그인 이름. 대소문자 구분 없이 유일
    password_hash  VARCHAR(255)    CHARACTER SET ascii NOT NULL,                                -- PasswordHasher 형식(pbkdf2-sha256$반복$소금$해시)
    created_at     DATETIME(3)     NOT NULL DEFAULT CURRENT_TIMESTAMP(3),
    PRIMARY KEY (account_id),
    UNIQUE KEY uq_accounts_name (name)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
