# WS06C-3C-3C-3C-3O — Early restore fence

Before durable restore preparation, register the exact reserved ownership snapshot, source, client and admission. Mark the reservation exposed and unified so generic unclaimed release and maintenance cannot retire it. Record send intent before dispatch. Retain barriers on ambiguous outcomes.

This is intentionally fail-closed scaffolding, not a live entry coordinator. The early registry has no retirement or handoff yet; existing PrepareUnifiedAdmission expects a fresh index and Active reservation, so it cannot consume this early reservation until explicit promotion is implemented. No startup guard changes. No automatic release, no claim or gameplay activation. Process restart loses in-memory records. Build and integration tests not run (SDK unavailable).
