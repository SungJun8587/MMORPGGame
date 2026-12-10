# WS06C-3C-4T

Exact association is recorded only for a newly inserted reservation with a current account owner, matching producer/world, phase zero, exposure one and character intent. Retry requires the same existing association; no historical backfill. Producer lock serializes registry writers. No Redis or ownership release is authorized by this association.

Production account recording and non-production zone recording remain mutually exclusive. The combined path is therefore dormant; do not enable experimental flags. Existing zone-only records remain unlinked. Migration 035 is required before using the new registry code.

Manual integration cases (not executed): exact new link; same retry; different owner; missing character intent; stale producer; missing SQL owner; legacy unlinked retry with owner; linked retry without owner; rollback on link insert failure; completed reservation retry. All mismatches must fail without modifying existing associations. Verify migration twice and compile both USE_MYSQL configurations.
