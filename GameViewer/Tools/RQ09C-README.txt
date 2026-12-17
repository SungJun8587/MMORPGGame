RQ09C - LOD state commit
Apply after RQ09B and RQ04E4. ZoneGl based on RQ04E4, adapter on RQ04E3D2.
GPU LOD add/remove actions are staged per adapter and committed only after successful offscreen render; diagnostic probe never commits. Failed pass discards staged actions. CPU path retains immediate updates. Promotion budget remains pass-local.
Limitations: final screen presentation is not transactional; accepted FBO followed by presentation failure can still commit. Cache timestamps and backend reset are not rolled back. No crossfade, GPU readiness preflight, Windows build or FPS test.
