UC07A/B: aligned LOD catalog and multi-resolution source.
Level 0 is full resolution; level n uses scale 2^n. Supply prebuilt sources
(e.g. CIMG) with ceil(full dimensions / scale) and chunk size full / scale.
All levels share the same logical grid. Edge chunks use ceil division.
Sources are borrowed and must have immutable geometry. No runtime resampling.
Use independent ChunkLoader/ChunkCache/ChunkGpuCache/ChunkUploadQueue per level;
do not mix plain ChunkKey values from different levels in one cache.
GetWorldBounds returns level-zero pixel coordinates, not game world units.
ReadChunkAsync transfers one owned reference; release it when finished.
GetSource returns the underlying source for existing loaders; its output
validation remains the source's responsibility when used directly.
No LOD selection, promotion, shared budget, or GameViewer integration yet.
Apply after UC06L and Core.Tests integration. Run dotnet test with
--filter FullyQualifiedName~LodChunkSourceTests. Build/runtime not verified.
