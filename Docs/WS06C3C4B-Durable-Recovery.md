# WS06C-3C-4B: durable recovery inventory foundation

Apply after 4A. Migration 028 is additive and is embedded by Game.Persistence.csproj. Existing schema configuration controls migration execution. No existing table is deleted.

The registry records immutable producer and operation identities. Account records use owner ID; reservation records use reservation ID and character ID, zone generation, ownership epoch and transfer ID. RecordAsync accepts exact duplicate identities and rejects conflicting reuse. SQL failures propagate; callers must retry with the same ID. This API is intentionally not connected to live admission or account release yet: producer fencing and atomic recording of release obligations are prerequisites. A row is not proof of safe release. No replay, state transition, deletion, or automatic recovery is enabled. The inspection SQL is read-only and limited to 1000 rows; the grouped count is global.

Next: integrate producer identity and fence writes, then atomically record obligations with authoritative transitions and implement evidence-based replay. Keep experimental flags disabled. Build and MySQL integration tests required; SDK unavailable in authoring environment.
