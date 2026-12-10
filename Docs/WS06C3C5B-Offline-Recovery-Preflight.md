# WS06C-3C-5B: offline recovery preflight

Diagnostic only; no startup wiring or account release. Requires exact older account identity, current producer row lock, strict attempt history, nonempty valid Redis token and read-only observation of old token absence. SQL-only claims deliberately rejected. Redis errors propagate and must be treated as failed observations. The history query uses a separate connection; this is not an atomic release transaction. External process fencing, authoritative Redis identity, complete writer coverage and reservation reconciliation remain prerequisites. Never use a true result as release authorization.

Tests added for current and unprovisioned producer rejection. Positive Redis and failure injection tests remain pending. No schema or configuration changes. Build and integration tests not run in this environment.
