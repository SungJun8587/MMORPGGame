# WS06C-3C-3C-3C-3H: local cancellation cleanup

Both unified cancellation paths use CancelUnifiedLocal on the zone control queue. Cancel before staging releases only the exact character index; the reservation tombstone remains. Staged cancellation requires exact ownership and session identity and successful existing staging cancellation. Any possibly dispatched claim blocks cleanup. No durable ACK, Redis mutation, or gameplay activation is introduced. Keep feature flags disabled.

Regression cases to run with .NET: cancel during restore validation; delayed completion; duplicate cancel; new reservation for same character; claim CAS before cancel; ordinary leave after authorization; staging cancellation failure. No runtime tests executed here.
