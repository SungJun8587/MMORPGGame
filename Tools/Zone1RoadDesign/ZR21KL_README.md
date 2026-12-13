# ZR21K-L
Requires ZR21AB through IJ, Python 3 + Pillow. Replace RoadDesignDialog.cs and rebuild GameTool.
Open Zone1 road editor, choose a full Zone1 world-map PNG exported without UI, cropped to exactly the full 500 x 500 world-unit extent (top-left origin). WebP must be converted to PNG first. Square aspect alone cannot verify geographic alignment; check existing path overlay before editing.
Commit draft, bake for textured overlay, or choose current server Block.json for collision audit. Colors: red both, orange client only, purple server only. Audit samples tile centers only. Outputs are unique staging directories. No deployment or collision changes. Existing baked roads in the background image remain visible; this is an additive preview, not a replacement compositor.
Windows compilation and UI testing required.
