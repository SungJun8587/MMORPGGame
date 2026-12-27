using System;

namespace Game.MapEditor;

/// <summary>Shared edit-history command path for keyboard, menu, and toolbar.</summary>
public sealed partial class EditorWindow
{
    private void ExecuteHistory(bool redo)
    {
        if (!AllowHistory()) return;
        try
        {
            bool changed = redo ? _history.Redo() : _history.Undo();
            if (!changed) return;
            _dirtyFile = _history.IsDirty;
            _sortedStale = true;
            _selection.RemoveAll(o => !_map.Objects.Contains(o));
            Say(redo ? "다시 실행 완료 (Ctrl+Y / Ctrl+Shift+Z)" : "실행 취소 완료 (Ctrl+Z)");
        }
        catch (Exception ex)
        {
            // Keep history position unchanged when a command delegate throws.
            Say((redo ? "다시 실행" : "실행 취소") + " 실패: " + ex.Message);
        }
    }
}
