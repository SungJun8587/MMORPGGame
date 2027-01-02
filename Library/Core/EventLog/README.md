# Core.EventLog — EL01~EL04

.NET 8, no external packages. Separate from LG14. In the server, EventLogging settings come from ServerDefaults.json (topology snapshot before start, or repository/deployment Config for legacy launches). Role-level EventLogging overrides the common values. Missing section means disabled in the server bridge. Existing LG14 settings and names are untouched. EventLogging.Directory is relative to AppContext.BaseDirectory unless absolute; for distinct deployed executables set an explicit common root where appropriate. Global AccountServer uses group/channel 0, group servers use topology scope (legacy defaults are explicitly configurable, group 1/channel 1).

## Writer

One EventFileWriter per run (never reuse RunId). UTF-8 no BOM JSONL, UTC day, .writing until closed and flushed, first part unsuffixed; time and size rotation. Bounded channel, one writer, bounded batch size, periodic flush or full batch, Flush(true) before acknowledging each admitted batch. WriteAsync waits for admission and durable receipt; TryWrite offers nonblocking admission with a receipt, false means rejected. Metrics DurableEvents/DurableBatches/RejectedEvents. Faults propagate to pending receipts and Completion. On rotation, sealed segments are already flushed. No guarantee against physical disk loss, filesystem corruption or a power loss after rename; no automatic deletion.

## Server events

AccountServer direct/internal auth result (password signup/login, token login, ticket consumption), including endpoint-level route/gate rejection. Does not record denied middleware requests, malformed transport requests or canceled requests without final outcomes. Direct login reports the HTTP result after ticket issuance. Ticket events are separately distinguished by AuthMethod. Remote Gateway authentication is not logged twice; legacy local Gateway authentication results are recorded locally. Gateway records one Connected at successful account binding (or legacy character login), and one Disconnected for that observed connection; raw CloseReason is mapped conservatively (RemoteClosed does not assert normal logout). Unauthenticated sockets are not session records. Zone records ZoneEntered after actual player registration (including owned admission), ZoneExited after removal/reset and remaining players at shutdown after tick stop. Zone exit without known cause is Unknown; no claims about committed final save or client acknowledgement. Zone account ID is absent because the existing protocol does not expose it; TransportSessionId and character ID join Gateway/Zone records within group/channel. Legacy transport IDs may repeat across runs: use source RunId and timestamps to disambiguate. Auth events have no game session until binding; no invented session or token IDs. Existing signed 64-bit account/character event field range retained; out-of-range IDs report event rejection instead of truncation. No password, token, hash, raw IP or name fields.

For server availability, the bridge is best effort: auth awaits admitted durable receipt for up to two seconds, then preserves the auth response; session/zone hooks never wait for disk. Queue rejection and failed receipt are counted and reported; a failure does not roll back the gameplay or authentication operation. Graceful shutdown attempts drain for up to five seconds (existing server shutdown receipt is not audit durability evidence). Forced exit may lose queued or not-yet-flushed events. A transactionally durable signup/currency ledger and outbox is still a later stage; no currency mutations are hooked. No LogServer/LogDB yet.

## Offline recovery

Use only for a stopped Run directory, owner lock required. Names, run ID, event category, version, record validation and size limits checked; record memory bounded to 1 MiB. Complete valid files sealed; valid complete prefix of partial file published from flushed temporary file, original moved to quarantine. Corrupt complete record or empty file quarantined intact for manual review. If a previous recovery published an identical prefix, preserve original in quarantine and do not publish twice; conflicting targets remain untouched. A crash may leave ignored .recovering files; inspect manually. Future collector must ignore .writing/.recovering/.quarantine and deduplicate EventId. File system permissions must prevent untrusted writers changing the spool. This is not an automatic startup sweep.

From repository root:
```powershell
dotnet build .\Library\Core\EventLog\Core.EventLog.csproj -c Release
dotnet run --project .\GameTest\EventLog\EventLog.Smoke.csproj -c Release
dotnet run --project .\GameTest\EventLog\EventLog.Smoke.csproj -c Release -- --recover-run "D:\AuditLogs\Group01\ZoneServer\Channel01-Zone01-Instance01\Run-<GUID>"
```

The smoke harness uses isolated temporary data unless explicitly invoked with --recover-run. Existing SharedPackages.props must be present. Build AccountServer, GatewayServer, ZoneServer against the actual full repository, then test authentication, duplicate/blocked login, link reset, normal and forced shutdown in a nonproduction test environment.
