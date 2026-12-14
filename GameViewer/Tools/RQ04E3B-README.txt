RQ04E-3B: experimental offscreen renderer foundation.
Requires RQ04E-1, E-2 and E-3A. Not connected to GameCanvas or MapScene.
TryRender callback must enumerate all required GPU ground draws, including after a miss,
and return false for unsupported operations. Never use CPU IGfx fallback inside this pass.
Only consume returned texture on true; otherwise redraw entire ground via CPU.
Caller must flush external batches, establish GL state as documented, restore viewport,
program, VAO, buffer, texture, blend, clear color and other changed state afterwards.
Exceptions propagate; caller must recover at integration boundary.
Dispose before context destruction. Remove immutable source before disposal/mutation.
Cache budget may prevent completion if visible textures exceed capacity.
No Windows build or GL runtime test performed.
