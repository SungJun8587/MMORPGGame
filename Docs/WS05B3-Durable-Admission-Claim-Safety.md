# WS05B-3: durable admission claim safety

Prerequisite: WS05B2. Apply relative to repository root.

Before reserving durable ownership, the experimental admission path now requires retained account claims and marks exposure under ZoneLock. Disconnect before marking prevents admission; disconnect after marking retains the SQL claim and Redis supervisor. A failed or ambiguous reservation also retains the claim for reconciliation. This is intentionally conservative, including definite reservation failures. No automatic release or Redis character lease is implemented here. The existing startup prohibition on ExperimentalOwnershipTransfer remains unchanged. Do not enable RetainExposedClaims in ordinary play: normal logout may require manual recovery.

Validation scenarios for a future integration harness (not executed):
- Disconnect before exposure: no reservation may be sent.
- Disconnect after exposure, before reservation response: claim retained.
- Reservation timeout after commit: claim retained.
- Missing account claim or disabled retention: no reservation.
- Legacy admission with default settings: unchanged.
- ExperimentalOwnershipTransfer enabled: startup remains rejected.

No schema changes. No .NET SDK available for compilation. Automatic release requires exact final receipt binding, disconnected-session identity and all outstanding admission/travel operations to be reconciled before deleting the account claim.
