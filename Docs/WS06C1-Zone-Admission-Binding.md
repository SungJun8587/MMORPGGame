# WS06C-1: Zone admission binding (experimental)
Apply after WS06B. No live routing changes or new configuration.

ZoneRouter.Seq is local to a Gateway, not an authoritative generation. The new adapter requires a generation supplied by a trusted Zone lifecycle coordinator; it never initializes Redis. It serializes operations per reservation and retains uncertain commits. Only Granted permits the caller to proceed, and the caller must revalidate the link and fence activation at Zone. A pending reservation is not an activation permission. A rejected reserve must not be followed by commit. Cancellation after a Redis request was sent may leave a reservation or commit in Redis.

Release requires authoritative removal and fencing of delayed activation. The method name is a contract, not proof verification. Never invoke it on Gateway disconnect alone. Commit uncertainty can leave pending state until TTL or active state until verified release. Keep bindings for reconciliation. No automatic generation replacement or Redis-loss recovery is implemented.

Next: authoritative Zone generation protocol, reservation ID carried through activation and removal ACK, persistent reconciliation, then wire all enter/transfer/exit paths. Keep production multi-Gateway disabled. Existing local capacity checks remain unchanged. No schema deletion.

Validation: ZIP integrity and BOM only; .NET SDK and Redis runtime unavailable. Required tests: concurrent reserve, disconnect during reserve/commit, stale link, delayed activation after removal, lost ACK, Redis restart, transfer and duplicate removal.
