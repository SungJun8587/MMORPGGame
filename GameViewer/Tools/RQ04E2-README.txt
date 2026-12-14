RQ04E2 - apply after RQ04C and RQ04E1.
Adds optional IGpuGroundGfx capability and GpuGroundBatch adapter.
LandscapeGround uses it only when the active IGfx implements the capability.
No existing renderer implements it yet; no runtime FPS change expected.
Next: framebuffer-backed IGfx integration, ordered fallback on the same target,
context lifecycle and GL state ownership, source eviction notifications.
Immediate flush is intentional to prevent LRU invalidating queued textures.
This is not cross-texture batching. Caller owns framebuffer, viewport, clipping,
premultiplied blend and GL state restoration. Immutable source only.
Windows build and GPU runtime not tested.
