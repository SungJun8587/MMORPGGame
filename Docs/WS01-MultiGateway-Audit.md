# WS01 — Multi Gateway / World audit

## Confirmed from source
- GatewayStartupGuard uses a persistent singleton id=1 in the world database. Production gateways cannot share that database concurrently. Do not delete the guard to enable scaling.
- ZoneServerMain rejects staging gameplay, secondary gateways and discovery in production. ProductionSecurity also restricts transport to loopback. Preserve these restrictions until authenticated encrypted transport and recovery are implemented.
- GatewaySessionIds uses a 31-bit namespace and 32-bit sequence. Null namespace returns zero; automatic allocation requires production and MySQL. Validate restart uniqueness in WS02.
- WorldAccountClaims uses account_id uniqueness and owner-qualified deletion; abnormal termination recovery remains to be designed. EnableAccountClaims requires production and MySQL.
- ZoneRouter reserves slots locally; BattleZone checks actual player count on normal entry and owned preflight. Keep authoritative zone admission. Test simultaneous admissions and rollback in WS03.
- PlayerJournalPath is documented as single-gateway only. ExperimentalOwnershipTransfer is rejected at startup. Do not enable it as a workaround.

## Changes
- Prevent signed integer overflow in local slot reservation.
- Correct namespace configuration diagnostic.
- Explain staging-only gameplay rejection in logs.

## Verification checklist (not executed)
- Build Game.sln and run existing account, travel, ownership recovery and MySQL tests.
- Single gateway: login, enter, transfer, disconnect, reconnect; verify slot counts return to baseline.
- Staging: two gateways with distinct nonzero namespaces; verify session IDs and concurrent zone admission.
- Production: second gateway against same database must fail closed; staging gameplay must be rejected.
- WS02: design durable process incarnation and writer fencing before relaxing startup guard.

No protocol, database schema, client or feature-default changes. No production multi-gateway support is claimed.
