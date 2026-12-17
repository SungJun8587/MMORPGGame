RQ07B - HQ grass source sampling
Base: RQ04E3D2 MapScene.cs; retain all other patches including RQ07A LandscapeGround.cs.
Zone1 grass (1/tile_s_grass) and meadow (2/tile_s_meadow) only: for HQ tiles and source sprites at least tile size, sample once instead of 2x2. Existing sharpening, tile size, chunk size, preview generation and other terrain unchanged. Disk cache suffix changed to avoid stale HQ baked terrain. Old disk cache files are not deleted.
Tradeoff: grass motifs become twice as wide in world space; this is not new texture art or a higher output resolution. Inspect repetition and visual density in game. Windows build and FPS not tested.
