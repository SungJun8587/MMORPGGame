using System;
using System.Collections.Generic;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _layerTab, _showTerrain = true;
    private bool _lockTile, _lockBlock, _lockObject, _lockSpawn;
    private bool AnyLayerLocked => _lockTile || _lockBlock || _lockObject || _lockSpawn;
    private bool AllowLayer(Tool tool)
    {
        bool locked = tool switch { Tool.Tile => _lockTile, Tool.Block => _lockBlock,
            Tool.Object or Tool.Select or Tool.Forest => _lockObject, Tool.Spawn => _lockSpawn, _ => false };
        if (locked) Say("Layer locked: " + tool);
        return !locked;
    }
    private bool AllowHistory()
    {
        if (!AnyLayerLocked) return true;
        Say("Unlock editable layers before Undo/Redo (history may span layers)");
        return false;
    }
    private void ToggleLayerTab() { _layerTab = !_layerTab; _inspectorScroll = 0; _inspectorVisible = true; }
    // Reuse the layer-tab row buffer without affecting the property-tab buffer.
    private readonly List<InspectorRow> _layerInspectorRows = new(24);
    private List<InspectorRow> LayerRows()
    {
        var rows = _layerInspectorRows;
        rows.Clear();
        void Layer(string name, bool visible, Action toggle, bool locked, Action change, Tool tool)
        {
            rows.Add(new(name, visible ? "표시" : "숨김", Edit: toggle));
            rows.Add(new("  편집 잠금", locked ? "잠김" : "해제", Edit: change));
            rows.Add(new("  편집 도구", _tool == tool ? "선택됨" : "선택", Edit: () => { _tool = tool; _palettePage = 0; }));
        }
        void View(string name, bool visible, Action toggle) => rows.Add(new(name, visible ? "표시" : "숨김", Edit: toggle));
        Layer("기본 지형", _showTerrain, () => _showTerrain = !_showTerrain, _lockTile, () => _lockTile = !_lockTile, Tool.Tile);
        Layer("충돌 영역", _showCollision, () => _showCollision = !_showCollision, _lockBlock, () => _lockBlock = !_lockBlock, Tool.Block);
        Layer("오브젝트 / 숲", _showObjects, () => _showObjects = !_showObjects, _lockObject, () => { _lockObject = !_lockObject; if (_lockObject) _selection.Clear(); }, Tool.Object);
        Layer("몬스터 스폰", _showSpawns, () => _showSpawns = !_showSpawns, _lockSpawn, () => _lockSpawn = !_lockSpawn, Tool.Spawn);
        View("고해상도 경관", _showLandscape, () => _showLandscape = !_showLandscape);
        View("그림자", _showShadows, () => _showShadows = !_showShadows);
        View("격자", _showGrid, () => _showGrid = !_showGrid);
        View("청크 격자", _showChunkGrid, () => _showChunkGrid = !_showChunkGrid);
        rows.Add(new("전체 편집 잠금", "실행", Edit: () => { _lockTile = _lockBlock = _lockObject = _lockSpawn = true; _selection.Clear(); }));
        rows.Add(new("전체 잠금 해제", "실행", Edit: () => { _lockTile = _lockBlock = _lockObject = _lockSpawn = false; }));
        return rows;
    }
}
