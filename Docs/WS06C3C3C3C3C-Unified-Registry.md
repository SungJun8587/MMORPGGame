# Unified admission registry and cancellation fence

Shared zone-thread registry prevents ordinary and unified entry from registering the same reservation. Unified entries retain source/session/character identity. Matching leave cancels preflight and clears its result; late completion checks the exact entry and cancellation. No claim, activation or removal ACK is issued for unified entries. Leave-before-enter uses existing tombstones. Shared cap: 100000; no eviction. At capacity new requests are refused. Preflight remains diagnostic; no durable cancellation or recovery is implemented. Keep distributed and experimental ownership modes disabled.

Test plan (not executed): ordinary then unified duplicate; unified then ordinary duplicate; matching leave during preflight; mismatched leave; leave before enter; late completion after link replacement; registry saturation.
