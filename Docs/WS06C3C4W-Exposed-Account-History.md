# WS06C-3C-4W — Exposed account history verification

Read-only registry predicate and integration assertions. No startup replay or account release is authorized by this predicate. A positive result only describes recorded history. The character intent primary key deduplicates repeated entries, so a new entry attempt without a reservation record may be invisible. Legacy entry paths also lack complete reservation evidence. Before automatic release, implement per-attempt durable intent and mandatory linkage before dispatch, prove external fencing, verify authoritative Redis lease and reservation state, and atomically release the exact SQL owner. No schema or configuration changes. Existing flags remain disabled.

Run the 4V Run-RecoveryTests.ps1 on a dedicated test environment. Tests include pending reservation, completed cancellation, second pending reservation, completed final receipt, missing character reservation. SDK/Docker unavailable in authoring environment; tests not executed.
