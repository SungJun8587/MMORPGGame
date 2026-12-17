RQ09A - LOD preference stabilization
Apply after RQ08B. LandscapeGround.cs is based on RQ07A (RQ07B-RQ08B modify MapScene.cs).
Retain 20% enter / 30% exit thresholds. First valid view selects immediately.
Subsequent preview entry requires 180 ms accumulated valid updates, capped at 50 ms per update.
Invalid scale resets dwell but retains preference. Disabling preview resets state.
No changes to decode, promotion budget, rendering or map data.
Test zoom around thresholds, rapid reversal, long pause, preview disabled, CPU/GPU paths.
Windows build and runtime performance not verified.
