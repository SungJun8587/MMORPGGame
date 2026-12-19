UC07EF - progressive LOD planning
Apply after UC07CD. No existing files overwritten.
Plan once per frame on render thread with visible keys in priority order.
Readiness callback must be a stable snapshot of complete GPU residents.
Requests are ordered missing coverage first, then one-step refinements.
DisplayLevel null means no resident; renderer needs its own placeholder.
Promotion cap applies only to retained resident -> finer transitions.
First coverage and emergency fallback are exempt. Zoom-out switches directly
to desired when resident. If a level fails permanently, caller needs a retry/
skip policy; this planner does not bypass unavailable intermediate levels.
Reset on zone/catalog change. Offscreen history is dropped each frame.
This is a planner, not a loader or GPU cache owner. Caller must protect
displayed textures before pumping uploads and revalidate before drawing.
Do not use TryGetResident as a pure readiness probe: it pins submitted keys
and can invalidate stale revisions. Cross-LOD scheduling/protection/budget
integration remains UC07GH. No actual GameViewer changes.
Tests: dotnet test Library/Core/Tests/Core.Tests.csproj -c Release --filter FullyQualifiedName~LodPromotionPlannerTests
