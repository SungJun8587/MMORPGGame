RQ03A - Always present the current gameplay frame
Base: RQ01_RQ02_RenderDiagnostics_Patch.zip
Apply at repository root. Back up local GameCanvas.cs first.
Changes: remove whole-frame replay and its second bitmap; preserve initial
world loading, GL/GDI presentation, and RQ diagnostics (held now always zero).
WorldFrameHoldMs is no longer used by GameCanvas; retained config compatibility.
Risk: when neither full chunk nor LOD is available, base terrain can be visible
until streaming completes. This does not fix authored seams or actual slow draws.
Test Release: login, character select, enter Zone1, move, auto combat, resize,
zone transition, return to login. Compare frame logs with RQ02 (held, P95/P99,
paint/present, ground readiness). Inspect terrain during streaming.
Rollback: restore previous GameCanvas.cs from RQ01/RQ02 or local backup.
Static checks only; Windows build/runtime not tested.
