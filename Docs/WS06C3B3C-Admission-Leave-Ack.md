# WS06C3B3C — positive removal ACK codec and binding

Apply after WS06C3B3B. Server-only packet 1098, 52 bytes: header, session u64 LE, character u64 LE, generation UUID, reservation UUID. No ACK is emitted or dispatched yet. Do not enable distributed admission. The caller must authenticate the registered link, retain original session/character identity, and fence queued activation before emitting ACK. The binding checks source, generation, reservation and expected identities before calling ReleaseRemovedAsync. Unclaimed release is separate and must only be used before sending activation. A lost ACK or replaced link retains capacity until recovery. MySQL final save is independent. No schema changes.

Validation required: roundtrip, wrong length/type, zero identities, wrong generation/reservation, wrong link, duplicate ACK, lost ACK, delayed activation, Redis timeout, final-save recovery. No .NET SDK or Redis executable available here.
