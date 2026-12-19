UC07C/D - projected pixel LOD selection and hysteresis
Requires UC07AB. No changes to existing sources or projects.
One LodSelector per camera/catalog; call once per frame with physical screen pixels
per level-zero pixel (not raw game zoom unless units match). For orthographic
nonuniform scale use max axis; SelectProjected is a convenience for a projected
rectangle with matching world bounds. For rotated/perspective cameras caller must
supply a conservative projected scale. Do not call per chunk on a shared selector.
Initial choice: coarsest level whose texel density meets demand, clamped.
Boundary between L and L+1 = 2^-(L+1). Default hysteresis 15%:
coarsen at <= boundary*0.85; refine at > boundary*1.15.
Inside band slight undersampling is intentional. Large jumps can skip levels.
Reset on camera/zone discontinuity. Desired LOD is not resident/rendered LOD.
No loading, GPU changes, temporal dwell, or cross-level budget in this patch.
GameViewer integration and EngineSettings.json wiring are deferred.
Tests are in Core.Tests; run dotnet test Library/Core/Tests/Core.Tests.csproj
-c Release --filter FullyQualifiedName~LodSelectorTests
Build/runtime not verified in authoring environment.
