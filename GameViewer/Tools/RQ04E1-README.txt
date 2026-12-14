RQ04E-1: standalone GPU ground texture cache foundation.
Not wired into GameCanvas or LandscapeGround; no runtime FPS change yet.
Requires current owning WGL context, immutable PArgb bitmaps, immediate consumption
of borrowed handles. Caller must flush pending draws and unbind cached texture
before cache misses, remove entries before source disposal, dispose before context
destruction. AbandonDestroyedContext is only for confirmed destroyed context.
128 MiB estimated RGBA8 storage, 2 attempts / 8 MiB per BeginFrame.
No mipmaps. Existing CPU fallback remains unchanged. Windows build and GL tests
not performed. Next: integrate with a GPU renderer and lifecycle, test alpha,
orientation, state restoration, eviction, context recreation and fallback.
