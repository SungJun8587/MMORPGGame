# WS06C-3C-3C-1 — Final payload guard

Prerequisite: WS06C3C3B. Keep distributed admission and experimental ownership disabled.

Legacy versioned saves are not proof of an authorized distributed transfer. Reject them in distributed mode and prevent legacy commit processing from releasing its barrier. Legacy mode retains its existing commit path, but duplicates must match the original wire payload exactly, including committed receipt retries. Payloads are retained for the existing receipt lifetime; this increases memory use.

Not a durable ownership integration. Next: bind reservation, transfer, epoch and authenticated source at issuance, then use exact durable owned receipt before releasing travel.

Validation scenarios (not executed): identical retry ACK; same epoch/revision altered payload rejected; distributed legacy versioned save rejected; legacy commit cannot release distributed barrier; normal non-distributed save regression.
