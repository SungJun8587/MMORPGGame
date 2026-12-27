// EditHistory.cs : 실행 취소/다시 실행. 편집 하나(획 하나, 오브젝트 하나)를 되돌리는 동작과 다시 하는 동작 한 쌍으로 쌓는다.
using System;
using System.Collections.Generic;

namespace Game.MapEditor;

public sealed class EditHistory
{
    private sealed class Cmd { public long Before, After, Cost; public Action Undo = () => { }; public Action Redo = () => { }; }

    private readonly List<Cmd> _cmds = new List<Cmd>();
    private long _next, _revision, _saved, _estimatedBytes;
    public long Revision => _revision;
    public bool IsDirty => _revision != _saved;
    public int UndoCount => _pos;
    public int RedoCount => _cmds.Count - _pos;
    public void MarkSaved() => _saved = _revision;
    public void MarkRecovered() { _saved = -1; }
    private int _pos;                                   // _cmds[0.._pos) 가 적용된 상태
    public const int Max = 500;
    private const long MaxEstimatedBytes = 128L * 1024 * 1024;

    public bool CanUndo { get { return _pos > 0; } }
    public bool CanRedo { get { return _pos < _cmds.Count; } }

    /// <summary>이미 적용한 편집을 기록한다. 되돌린 상태에서 새 편집을 하면 뒤쪽 기록은 버린다.</summary>
    public void Push(Action undo, Action redo, long estimatedBytes = 0)
    {
        // A history entry must always be reversible in both directions.
        // Validate before truncating the redo branch so a bad caller cannot
        // destroy otherwise valid history.
        ArgumentNullException.ThrowIfNull(undo);
        ArgumentNullException.ThrowIfNull(redo);
        if (_pos < _cmds.Count)
        {
            for (int i = _pos; i < _cmds.Count; i++) _estimatedBytes -= _cmds[i].Cost;
            _cmds.RemoveRange(_pos, _cmds.Count - _pos);
        }
        _cmds.Add(new Cmd { Undo = undo, Redo = redo, Before = _revision, After = ++_next, Cost = Math.Clamp(estimatedBytes, 0L, long.MaxValue / (Max + 1)) });
        _revision = _next;
        _estimatedBytes += _cmds[_cmds.Count - 1].Cost;
        while (_cmds.Count > 1 && (_cmds.Count > Max || _estimatedBytes > MaxEstimatedBytes))
        { _estimatedBytes -= _cmds[0].Cost; _cmds.RemoveAt(0); }
        _pos = _cmds.Count;
    }

    public bool Undo() { if (!CanUndo) return false; var cmd = _cmds[_pos - 1]; cmd.Undo(); --_pos; _revision = cmd.Before; return true; }
    public bool Redo() { if (!CanRedo) return false; var cmd = _cmds[_pos]; cmd.Redo(); ++_pos; _revision = cmd.After; return true; }
    public void Clear()
    {
        bool wasDirty = IsDirty;
        _cmds.Clear(); _estimatedBytes = 0; _pos = 0; _revision = ++_next;
        // Clear removes undo commands, not unsaved changes in the map.
        _saved = wasDirty ? -1 : _revision;
    }
}
