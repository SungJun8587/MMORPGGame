RQ04E-3A: standalone color FBO owner, not connected to GameCanvas.
Apply at MMORPGGame root (GameViewer relative paths).
Uses existing Core.Gfx.Gl and GpuTextureDomain/Handle.
Caller must set/restore viewport, clear, blend, scissor and other draw state.
TryBegin -> draw -> End in finally; only sample after successful drawing.
Do not retain borrowed texture across passes, resize or disposal.
Before resize/disposal unbind attachment on all texture units and FBO targets.
64 MiB per target pixel budget; transactional resize may temporarily use both targets.
No depth attachment. No CPU readback. No settings change.
Windows build and GL runtime tests pending: same-size reuse, resize, failed allocation,
binding restoration, orientation, alpha, context teardown.
