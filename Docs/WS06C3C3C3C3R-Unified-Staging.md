# WS06C-3C-3C-3C-3R — Unified staging coordinator

Private integration helper only; no live caller. Reserves Redis capacity, retains account exposure, reserves MySQL ownership, invokes unified restore/authorize, and always hands off to early cancellation. No Enter packet or gameplay route. Return true means restore authorization succeeded, not cancellation completion or admission. Legacy durable entry explicitly rejects distributed mode. Existing startup guard unchanged.

Uncertain MySQL reservation, Redis release failure, partial registry insertion and disconnected Zone still require reconciliation. No restart recovery. Do not enable experimental flags. Next: test staging and complete claim/activation/final receipt before live dispatch.

Validation: ZIP CRC and C# BOM only; no .NET SDK or integration tests.
