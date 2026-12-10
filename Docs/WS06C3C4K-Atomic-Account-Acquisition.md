# WS06C-3C-4K — Atomic account acquisition

Opt-in through existing Recovery.EnableAccountRecording (keep false). After Redis acquisition, insert recovery identity/token and SQL account claim in one transaction under the current producer row lock. No migration. Pending records now also describe live accounts; they are never release authorization. Existing live release worker still requires local release proof. Replay remains limited to SQL_RELEASED.

An ambiguous SQL outcome denies login and retains the Redis supervisor until shutdown/offline reconciliation. This can block the account and consume memory; no automatic cleanup is safe yet. A crash before SQL commit can leave a Redis-only lease until TTL. No pre-Redis intent, zone reconciliation, or failover proof is implemented. External fencing remains mandatory.

## Manual integration cases (not executed)
- SQL-only and Redis-backed successful login: exact pending row/token and account row both exist.
- Duplicate account: neither new recovery row nor new claim commits.
- Producer rotation before transaction: no claim or evidence commits.
- Disconnect after successful claim before bind: existing release queue advances phase.
- Kill before commit: no SQL pair; Redis TTL fallback.
- Lose commit response: deny login, retain supervisor; inspect exact owner offline.
- Kill after commit: both rows persist; pending must not be automatically released.
- Normal release: phase 0 -> 1 -> 2; new owner unaffected.
- Feature off: legacy path unchanged.
