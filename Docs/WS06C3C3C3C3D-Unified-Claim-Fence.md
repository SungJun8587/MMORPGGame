# Unified claim cancellation fence

Apply after WS06C3C3C3C3C. One attempt per registered unified reservation. Cancel and start compete through CAS. Cancellation before start prevents dispatch; cancellation after start does not prove Redis did not execute. Observation remains possible in state 3 and must never authorize activation. Preflight timeout is recorded as Unavailable on the control queue, unless cancelled or stale.

No live ClaimOnceAsync caller is introduced. No removal ACK or ownership release is authorized. Existing restore/activate dispatch is blocked in admission mode; durable cancellation and staging must be integrated before enabling mutation. Keep experimental ownership and admission disabled.

Test cases for future runtime validation: cancel before start; simultaneous cancel/start; duplicate start; observe after cancellation before/after dispatch; timeout; stale link; duplicate reservation. These are proposed tests, not executed results.
