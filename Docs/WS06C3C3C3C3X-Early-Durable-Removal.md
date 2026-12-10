# WS06C-3C-3C-3C-3X

Early restore recovery now waits for the exact 3W durable removal ACK after MySQL Released readback and Redis release when a restore send was attempted. Unsent restores retain the existing no-remote-proof path. Missing ACK retains Gateway barriers and uses existing retry/backoff. Zone local cancellation and local proof now explicitly reject activation attempts, even when no entity remains.

Validation scenarios (not executed): unsent restore; sent restore with lost local ACK; lost durable ACK; wrong generation/session/epoch/transfer; activation attempted but entity absent; disconnected peer. No flags enabled. Partial retirement, uncertain claims, restart recovery and actual gameplay dispatch remain unresolved. No build or integration test executed.
