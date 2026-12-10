# WS06C-3C-3D-11 — Unified leave staging

Activated unified entries now fence delayed activation and call the existing BattleZone.HandleLeave on the zone control queue, only for the exact claimed session and source. Final snapshots use the existing owned final protocol. Repeated leave requests cannot remove a different session. Gateway retries the leave wire only while the exact unified binding and final-save source barrier remain. Ordinary unclaimed Redis recovery remains excluded.

This is not an activation or deployment approval. Never-activated timeout recovery, ambiguous activation, partial handoff, link replacement, restart reconciliation and account return failure remain unresolved. No runtime tests or compilation were performed. Keep experimental settings disabled. Suggested tests: confirmed leave, duplicate leave, lost first leave, stale source, mismatched session, final ACK loss, and concurrent disconnect.
