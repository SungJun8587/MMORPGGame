# WS06C-3C-3C-3C-3T

Prepared shared owned player creation with explicit response callback, including replay and failure ACK. Legacy callers retain their existing packet format. Added a private, uncalled unified activation helper for serialized Zone control execution. It retains claimed reservations on failures and fences ambiguous links.

Not wired to claim completion or receive dispatch: Gateway confirmation, exact request correlation including hero, claimed cancellation, final save and restart recovery must be completed first. Do not enable experimental flags. No runtime or compilation validation performed.

Required tests: legacy ACK compatibility; extended ACK identity; duplicate replay without rewards; wrong hero/epoch/reservation; failed ACK after commit; failed entity creation; disconnect and claimed cancellation.
