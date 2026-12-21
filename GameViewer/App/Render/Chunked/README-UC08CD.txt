[Tools 정리 안내 / 2026-12-21]
이 문서의 Tools 경로와 제작·테스트 명령은 과거 기록입니다. GameViewer의 Tools 폴더는 제거되며, 원본과 제작 스크립트는 별도 백업에 보관합니다. 현행 검증 도구는 GameTool/Scripts에서 실행합니다.

UC08CD partial integration, opt-in only.
Apply after RQ10F and UC08AB. Changed two C# files.
GpuGroundGfxAdapter.UnifiedLayerDraw is an optional per-pass callback.
Caller must supply bridges matching every successfully loaded authored layer,
with matching blend/feather policy. Return false for missing coverage; discard
the entire offscreen pass if Accepted is false, then use legacy CPU rendering.
Do not retry legacy drawing into the partially populated framebuffer.
The callback must submit borrowed textures immediately; no retained texture IDs.
No automatic activation, no base terrain replacement, no new resource ownership.
Before enabling, ensure per-layer budgets sum to the desired frame budget,
shared pool lifetime and render context are correct, and dispose bridges before pool.
Legacy update/readiness metrics remain unchanged.
Project references: App/GameViewer.App.csproj must reference
../../Library/Core/Graphics/Gfx/Core.Graphics.Gfx.csproj and
../../Library/Core/Graphics/Chunked/Core.Graphics.Chunked.csproj.
Tools/RenderSnapshot.csproj explicitly includes ../App/Render/Chunked/*.cs
and needs the same references. Merge into current projects, do not overwrite.
No build or GPU execution performed.
