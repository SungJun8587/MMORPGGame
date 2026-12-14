RQ04E-3D1: SceneRenderer optional ground pass seam.
Existing Draw always passes null; no runtime behavior change intended.
Callback must render complete ground, including clear color and shake, and return true only if matching texture is ready for presentation. False must leave CPU rendering usable. Caller must handle exceptions and late presentation failure. Do not activate until presenter fallback and IGfx adapter are implemented.
Windows build and visual tests not run.
