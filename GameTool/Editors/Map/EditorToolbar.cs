using System;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _toolbarVisible = true;
    private const int ToolbarCell = 36, ToolbarHeight = 48;
    private static readonly string[] ToolbarNames = {
        "저장 (Ctrl+S)", "실행 취소 (Ctrl+Z)", "다시 실행 (Ctrl+Y)", "선택 (5)",
        "타일 브러시 (1)", "충돌 브러시 (2)", "오브젝트 (3)", "몬스터 스폰 (4)", "숲 (6)",
        "선", "사각형", "채운 사각형", "타원", "채운 타원", "영역 채우기", "브러시 감소", "브러시 증가", "전체 맵 (Home)", "격자 (G)", "작업실 (Tab)"
    };
    private int ToolbarColumns => Math.Max(1, (_cam.Width - 8) / ToolbarCell);
    private int ToolbarRows => (ToolbarNames.Length + ToolbarColumns - 1) / ToolbarColumns;
    private int ToolbarBottom => ToolbarRows * ToolbarHeight;
    private bool OverToolbar() => _toolbarVisible && MouseState.Position.Y >= 0 && MouseState.Position.Y < ToolbarBottom;
    private int ToolbarHit()
    {
        if (!OverToolbar()) return -1;
        float x = MouseState.Position.X - 4, y = MouseState.Position.Y;
        if (x < 0 || x >= ToolbarColumns * ToolbarCell || y % ToolbarHeight >= 40) return -1;
        int i = (int)(y / ToolbarHeight) * ToolbarColumns + (int)(x / ToolbarCell);
        return i < ToolbarNames.Length ? i : -1;
    }
    private string? ToolbarHover() { int i = ToolbarHit(); return i < 0 ? null : ToolbarNames[i]; }
    private bool ToolbarEnabled(int i) => !Editing && !_panning && !_miniDrag && _layoutDrag == 0 && (i switch { 1 => !AnyLayerLocked && _history.CanUndo, 2 => !AnyLayerLocked && _history.CanRedo, 15 => _brush > 1, 16 => _brush < 32, _ => true });
    private bool ToolbarSelected(int i) => i switch {
        3 => _tool == Tool.Select, 4 => _tool == Tool.Tile && _shape == Shape.Brush, 5 => _tool == Tool.Block && _shape == Shape.Brush,
        6 => _tool == Tool.Object, 7 => _tool == Tool.Spawn, 8 => _tool == Tool.Forest,
        >= 9 and <= 14 => (_tool == Tool.Tile || _tool == Tool.Block) && (int)_shape == i - 8,
        18 => _showGrid, _ => false };
    private void ClickToolbar()
    {
        int i = ToolbarHit(); if (i < 0 || !ToolbarEnabled(i)) return;
        try {
            switch (i) {
                case 0: Save(); break;
                case 1: case 2:
                    if (i == 1 ? _history.Undo() : _history.Redo()) { _dirtyFile = _history.IsDirty; _sortedStale = true; _selection.RemoveAll(o => !_map.Objects.Contains(o)); } break;
                case 3: _tool = Tool.Select; break;
                case 4: _tool = Tool.Tile; _shape = Shape.Brush; break;
                case 5: _tool = Tool.Block; _shape = Shape.Brush; break;
                case 6: _tool = Tool.Object; break;
                case 7: _tool = Tool.Spawn; break;
                case 8: _tool = Tool.Forest; break;
                case >= 9 and <= 14: if (_tool != Tool.Tile && _tool != Tool.Block) _tool = Tool.Tile; _shape = (Shape)(i - 8); break;
                case 15: _brush = Math.Max(1, _brush - 1); break;
                case 16: _brush = Math.Min(32, _brush + 1); break;
                case 17: Fit(); break;
                case 18: _showGrid = !_showGrid; break;
                case 19: ShowWorkspace(); break;
            }
            if (i >= 3 && i <= 14) _palettePage = 0;
        } catch (Exception ex) { Say(ex.Message); }
    }
    private void DrawToolbar(Batch b)
    {
        if (!_toolbarVisible) return;
        b.Texture(0);
        b.Rect(0, 0, _cam.Width, ToolbarBottom, new Color4(.10f,.12f,.16f,1f));
        int hover = ToolbarHit();
        for (int i=0; i<ToolbarNames.Length; i++) {
            float x=4+i%ToolbarColumns*ToolbarCell, y=4+i/ToolbarColumns*ToolbarHeight;
            bool enabled=ToolbarEnabled(i), selected=ToolbarSelected(i);
            b.Rect(x,y,32,32, selected ? new Color4(.18f,.39f,.60f,1f) : hover==i && enabled ? new Color4(.30f,.35f,.43f,1f) : new Color4(.19f,.22f,.27f,1f));
            var c = enabled ? new Color4(.90f,.94f,1f,1f) : new Color4(.40f,.43f,.48f,1f);
            void L(float a,float d,float e,float f) => b.Line(x+a,y+d,x+e,y+f,2,c);
            void R(float a,float d,float w,float h) => b.RectOutline(x+a,y+d,w,h,2,c);
            void C(float a,float d,float r) => b.CircleOutline(x+a,y+d,r,20,2,c);
            switch(i) {
                case 0: R(7,6,18,20); R(11,6,10,7); R(11,18,10,8); break;
                case 1: case 2: float sign=i==1?1:-1; L(16-9*sign,13,16+8*sign,13); L(16-9*sign,13,16-3*sign,7); L(16-9*sign,13,16-3*sign,19); L(16+8*sign,13,16+8*sign,24); break;
                case 3: L(9,5,9,25); L(9,5,24,19); L(9,25,15,19); L(15,19,24,19); break;
                case 4: L(9,24,24,9); L(12,27,27,12); L(24,9,27,12); R(6,21,6,6); break;
                case 5: R(6,7,20,18); L(6,16,26,16); L(16,7,16,16); L(11,16,11,25); L(21,16,21,25); break;
                case 6: R(7,8,18,18); L(7,8,16,4); L(16,4,25,8); break;
                case 7: C(16,11,5); L(8,26,10,19); L(10,19,22,19); L(22,19,24,26); break;
                case 8: L(16,5,7,20); L(16,5,25,20); L(7,20,25,20); L(16,20,16,28); break;
                case 9: L(6,26,26,6); break;
                case 10: R(6,7,20,18); break;
                case 11: b.Rect(x+6,y+7,20,18,c); break;
                case 12: C(16,16,10); break;
                case 13: b.CircleFill(x+16,y+16,10,20,c); break;
                case 14: L(6,14,16,5); L(16,5,25,14); L(25,14,15,24); L(15,24,6,14); L(8,15,23,15); break;
                case 15: case 16: L(7,16,25,16); if(i==16)L(16,7,16,25); break;
                case 17: R(6,6,20,20); R(11,11,10,10); break;
                case 18: R(6,6,20,20); L(16,6,16,26); L(6,16,26,16); break;
                case 19: R(6,6,20,20); L(13,6,13,26); L(13,13,26,13); break;
            }
        }
    }
}
