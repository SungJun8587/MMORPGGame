RQ09D - Zoom scale cache stability
Apply after RQ09C. Only LandscapeGround.cs changes.
GDI scaled bitmap cache: retain exact hits; defer new builds until screen scale
has remained within 0.1% of its reference for 150 ms. Initial view also waits.
Direct original-image drawing remains the fallback, preserving interpolation.
Existing cache entries, memory budget and one-build-per-pass limit are retained.
GPU and Skia paths are unchanged. Diagnostic zoomBuildDeferrals is cumulative.
No camera input or zoom animation changes. Direct scaling can still be expensive.
Windows build, visual tests and FPS measurements not performed.
