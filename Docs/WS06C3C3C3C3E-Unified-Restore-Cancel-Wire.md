# Unified restore / authorize / cancel wire codecs

Adds generation and reservation suffixes to six existing request/receipt types. Exact extended size and header are checked before decoding the original body with its original header. Legacy handlers remain unchanged and reject extended sizes. Restore receipts do not prove activation; cancel receipts do not prove durable release. No dispatch, database mutation, Redis claim or activation is enabled. Restore does not carry a client session ID; later orchestration must bind it to the authenticated reservation and validate the durable snapshot. Keep distributed admission and experimental ownership disabled.

Validation required: round trip all six codecs, reject legacy and truncated packets, wrong types, empty GUIDs, malformed bodies, and mismatched reservation/generation at dispatch. Compile and integration tests pending.
