UC07GH requires UC06L and UC07EF.
Coordinator owns per-level CPU/GPU caches; borrow source and shared pool. External loaders
must use GetCpuCache(level), publish returned requests grouped by level, and stop before disposal.
Draw callback must submit immediately, not retain IDs. Run once per frame on GL owner thread.
CPU budget is fixed equal partitions (remainder level zero), not global dynamic LRU.
GPU shared pool uses preflight reclaim across peers, local LRU first then level order,
not global timestamp LRU. Only selected display residents and submitted textures protected.
Partial uploads are not reclaimed across levels; obsolete requests cancel next frame.
One shared upload budget, no prefetch; time soft and excludes planning/draw.
Plan is pre-upload snapshot; new textures appear next frame. Concurrent CPU revision changes
can invalidate a planned draw; caller must serialize edits with frame or tolerate missing draw.
No GameViewer integration, no actual .NET or GL test executed.
