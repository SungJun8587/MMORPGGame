# ZR21I-J: read-only collision audit
Requires ZR21AB and EF, Python 3 and Pillow. Run from repository root:

    Tools\Zone1RoadDesign\AuditRoads.bat GameData\Maps\zone1.map.json "PATH_TO_CURRENT_Block.json" GameViewer\Assets\Maps\Zone1\Ground\ZR02VisualRoad\Landscape.json Tools\Zone1RoadDesign\AuditOutput

Replace PATH_TO_CURRENT_Block.json with the actual server file. Output must not exist. Chunks are staged, never deployed. RoadAudit.json lists blocked road tile centers; RoadAudit.png shows clear (beige), both blocked (red), client only (orange), server only (purple). Client checks explicit flags and tile definitions; server checks exported Circle/Rect geometry. This does not check character radius, client object colliders separately, visual overlap with other layers, or runtime movement. No automatic collision removal. Use current matching map and server data before deciding any edits.
