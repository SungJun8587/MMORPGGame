RQ05B: GDI+ landscape edge sampling
Apply after RQ05A. TileFlipXY on cached resize and direct GDI+ draws. Shared ImageAttributes disposed with scale cache. Existing rounded destination edges, GPU and Skia paths unchanged. No overlap or asset changes. Windows build and visual verification required. Test zoom, camera movement, mixed LOD, transparent edges, CPU fallback.
