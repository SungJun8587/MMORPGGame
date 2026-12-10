# Durable entry attempt

The admission coordinator creates a new GUID before exposure. Exposure and attempt insertion commit together. The unified reservation transaction binds the exact attempt to the exact owner and character before ownership mutation or restore dispatch. An unlinked attempt is unresolved, including failures before reservation. Legacy admissions remain unlinked. Historical rows are not backfilled. Existing history query is not release authority; automatic exposed account replay remains disabled.

Manual checks: repeat entry for the same character; verify distinct attempts. Stop before reservation; verify NULL zone_recovery_id. Reject a mismatched owner, character or attempt; verify rollback. Retry an exact pending reservation; reject a different attempt or omission. Verify existing non-recording paths remain unchanged. No SDK or database execution in authoring environment.
