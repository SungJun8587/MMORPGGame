using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using Game.MapCore;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _inspectorVisible = true;
    private int _inspectorTexture;
    private int _inspectorTextureWidth;
    private int _inspectorTextureHeight;
    private string? _inspectorCache;
    // CPU-side surface is retained until the Inspector dimensions change.
    private Bitmap? _inspectorBitmap;
    private Graphics? _inspectorGraphics;
    private readonly StringBuilder _inspectorKeyBuilder = new(512);
    // Reuse GDI objects and the retained drawing surface across redraws.
    private Font? _inspectorBodyFont;
    private Font? _inspectorTitleFont;
    private SolidBrush? _inspectorTextBrush;
    private SolidBrush? _inspectorRowBrush;
    private StringFormat? _inspectorTextFormat;

    private void EnsureInspectorDrawingResources()
    {
        _inspectorBodyFont ??= new Font("Malgun Gothic", 9);
        _inspectorTitleFont ??= new Font("Malgun Gothic", 11, FontStyle.Bold);
        _inspectorTextBrush ??= new SolidBrush(Color.FromArgb(235, 239, 245));
        _inspectorRowBrush ??= new SolidBrush(Color.FromArgb(47, 55, 68));
        _inspectorTextFormat ??= new StringFormat
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
    }
    private const int InspectorRowHeight = 30;
    private int InspectorWidth => Math.Min(_layoutRight, _cam.Width / 3);
    private int InspectorTop => (_toolbarVisible ? ToolbarBottom : 0) + 4;
    private int InspectorX => _cam.Width - InspectorWidth;
    private bool InspectorActive =>
        _inspectorVisible && !_atlasPanel && _cam.Width >= 800 &&
        ContentBottom >= InspectorTop + 310 &&
        InspectorWidth > 8 && InspectorHeight >= 66;
    private bool OverInspector() => InspectorActive && MouseState.Position.X >= InspectorX && MouseState.Position.X < _cam.Width && MouseState.Position.Y >= InspectorTop && MouseState.Position.Y < InspectorTop + InspectorHeight;
    private readonly record struct InspectorRow(string Label, string Value, Action? Minus = null, Action? Plus = null, Action? Edit = null);
    // Shared immutable shape labels avoid allocating an array during every redraw.
    private static readonly string[] InspectorShapeLabels =
        { "브러시", "직선", "사각형", "채운 사각형", "타원", "채운 타원", "채우기" };

    // Reuse frequently displayed edit actions instead of allocating closures per frame.
    private Action? _editInspectorX;
    private Action? _editInspectorY;
    private Action? _editInspectorRotation;
    private Action? _editInspectorScale;
    private void EnsureInspectorEditActions()
    {
        _editInspectorX ??= () => EditSelectionCoordinate(true);
        _editInspectorY ??= () => EditSelectionCoordinate(false);
        _editInspectorRotation ??= () => EditSelectionTransform(true);
        _editInspectorScale ??= () => EditSelectionTransform(false);
    }

    // The Inspector is queried by painting, scrolling and mouse handling. Reuse
    // its row buffer, but rebuild values and actions on every query so edits,
    // selection changes and external map mutations cannot leave stale data.
    private readonly List<InspectorRow> _inspectorRows = new(24);
    // Reuse the membership index for large selections and edit validation.
    // Rebuild it on each query: map mutations must never leave stale entries.
    private readonly HashSet<MapObject> _inspectorLiveObjects = new();
    private HashSet<MapObject> InspectorLiveObjects()
    {
        _inspectorLiveObjects.Clear();
        _inspectorLiveObjects.UnionWith(_map.Objects);
        return _inspectorLiveObjects;
    }
    private List<InspectorRow> InspectorRows()
    {
        if (_layerTab) return LayerRows();
        var rows = _inspectorRows;
        rows.Clear();
        void Toggle(string label, bool value, Action action) => rows.Add(new(label, value ? "ON" : "OFF", Edit: action));
        void Info(string label, string value) => rows.Add(new(label,value));
        void ActionRow(string label, Action action) => rows.Add(new(label,"열기",Edit:action));
        if (_tool == Tool.Tile || _tool == Tool.Block)
        {
            if (_tool == Tool.Tile) { var t = CurrentTile(); Info("타일", t == null ? "-" : $"{t.Id}: {t.Name}"); Info("기본 충돌", t == null ? "-" : t.Blocked ? "차단" : "통행"); }
            rows.Add(new("브러시 크기", _brush.ToString(),
                () => _brush = _brush <= 1 ? 1 : Math.Min(32, _brush - 1),
                () => _brush = _brush >= 32 ? 32 : Math.Max(1, _brush + 1)));
            rows.Add(new("그리기", InspectorShapeLabels[Math.Clamp((int)_shape, 0, InspectorShapeLabels.Length - 1)],
                () => _shape = (Shape)((Math.Clamp((int)_shape, 0, InspectorShapeLabels.Length - 1) + InspectorShapeLabels.Length - 1) % InspectorShapeLabels.Length),
                () => _shape = (Shape)((Math.Clamp((int)_shape, 0, InspectorShapeLabels.Length - 1) + 1) % InspectorShapeLabels.Length)));
            Toggle("원형 브러시",_roundBrush,()=>_roundBrush=!_roundBrush);
            if (_tool == Tool.Tile) rows.Add(new("지형 마스크",_terrainMask?.ToString() ?? "OFF",Edit:()=>{_terrainMask=null; Say("Terrain mask cleared");}));
        }
        else if (_tool == Tool.Spawn)
        {
            rows.Add(new("몬스터 ID",_monsterId.ToString(),()=>_monsterId=Math.Max(1u,_monsterId-(_monsterId>1?1u:0u)),()=>{if(_monsterId<uint.MaxValue)_monsterId++;},()=>InspectorNumber("몬스터 ID",1,uint.MaxValue,_monsterId,v=>_monsterId=(uint)v)));
            rows.Add(new("스폰 수량",_spawnCount.ToString(),
                () => _spawnCount = _spawnCount <= 1u ? 1u : _spawnCount - 1u,
                () => _spawnCount = _spawnCount >= 999u ? 999u : _spawnCount + 1u,
                () => InspectorNumber("스폰 수량",1,999,_spawnCount,v=>_spawnCount=(uint)v)));
            rows.Add(new("스폰 반경",$"{_spawnRadius:0.0}",
                () => _spawnRadius = float.IsFinite(_spawnRadius) ? Math.Clamp(_spawnRadius - 1f, 1f, 200f) : 1f,
                () => _spawnRadius = float.IsFinite(_spawnRadius) ? Math.Clamp(_spawnRadius + 1f, 1f, 200f) : 1f,
                () => InspectorNumber("스폰 반경",1,200,
                    !float.IsFinite(_spawnRadius) ? 1m :
                    _spawnRadius <= 1f ? 1m : _spawnRadius >= 200f ? 200m : (decimal)_spawnRadius,
                    v => _spawnRadius = (float)v,1)));
        }
        else if (_tool == Tool.Forest)
        {
            rows.Add(new("배치 밀도",$"{_forestDensity:0.00}",
                () => _forestDensity = float.IsFinite(_forestDensity)
                    ? Math.Clamp(_forestDensity / 1.25f, .25f, 12f) : .25f,
                () => _forestDensity = float.IsFinite(_forestDensity)
                    ? Math.Clamp(_forestDensity * 1.25f, .25f, 12f) : .25f));
            Info("다음 시드",_forestSeed.ToString());
            Toggle("전체 오브젝트 지우기",_eraseAllObjects,()=>{_eraseAllObjects=!_eraseAllObjects;});
        }
        else if (_tool == Tool.Object)
        {
            Info("템플릿",_tplIdx >= 0 && _tplIdx < _templateNames.Count ? _templateNames[_tplIdx] : "-");
            rows.Add(new("배치 회전",$"{_ghostRot:0}°",
                () => _ghostRot = (((_ghostRot % 360) + 360) % 360 + 345) % 360,
                () => _ghostRot = (((_ghostRot % 360) + 360) % 360 + 15) % 360));
            ActionRow("템플릿 검색",SearchTemplate);
        }
        else if (_tool == Tool.Select)
        {
            EnsureInspectorEditActions();
            // Inspector actions operate only on objects still belonging to this map.
            // Remove stale references before invoking existing history-aware editor commands.
            if (_selection.Count != 0)
            {
                // Avoid allocating a map-sized HashSet on every Inspector redraw
                // for the common case of one or a few selected objects.
                if (_selection.Count <= 8)
                {
                    _selection.RemoveAll(o => !_map.Objects.Contains(o));
                }
                else
                {
                    var liveObjects = InspectorLiveObjects();
                    _selection.RemoveAll(o => !liveObjects.Contains(o));
                }
            }
            Info("선택 개수", _selection.Count.ToString());
            if (_selection.Count == 1)
            {
                var o = _selection[0];
                Info("템플릿", o.Template);
                rows.Add(new("위치 X", $"{o.X:0.0}", Edit: _editInspectorX));
                rows.Add(new("위치 Y", $"{o.Y:0.0}", Edit: _editInspectorY));
                rows.Add(new("회전", $"{o.Rotation:0.##}°", Edit: _editInspectorRotation));
                rows.Add(new("크기", $"{o.Scale:0.00}", Edit: _editInspectorScale));
            }
            else if (_selection.Count > 1)
            {
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
                bool sameRotation = true, sameScale = true;
                float firstRotation = _selection[0].Rotation, firstScale = _selection[0].Scale;
                // One traversal computes both selection bounds and mixed-value state.
                foreach (var o in _selection)
                {
                    minX = Math.Min(minX, o.X); minY = Math.Min(minY, o.Y);
                    maxX = Math.Max(maxX, o.X); maxY = Math.Max(maxY, o.Y);
                    if (Math.Abs(o.Rotation - firstRotation) > 0.001f) sameRotation = false;
                    if (Math.Abs(o.Scale - firstScale) > 0.001f) sameScale = false;
                }
                Info("선택 범위", $"{maxX-minX:0.0} × {maxY-minY:0.0}");
                Info("중심 좌표", $"{((double)minX+maxX)/2:0.0}, {((double)minY+maxY)/2:0.0}");
                rows.Add(new("회전", sameRotation ? $"{firstRotation:0.##}°" : "혼합", Edit: _editInspectorRotation));
                rows.Add(new("크기", sameScale ? $"{firstScale:0.00}" : "혼합", Edit: _editInspectorScale));
                rows.Add(new("중심 X", $"{((double)minX+maxX)/2:0.0}", Edit: _editInspectorX));
                rows.Add(new("중심 Y", $"{((double)minY+maxY)/2:0.0}", Edit: _editInspectorY));
            }
            if (_selection.Count > 0)
            {
                ActionRow("속성 / 그룹 편집", EditObjectProperties);
                rows.Add(new("회전 (15°)", "− / +", () => Rotate(-15), () => Rotate(15)));
                rows.Add(new("크기 (10%)", "− / +", () => ScaleSelection(1f / 1.1f), () => ScaleSelection(1.1f)));
                ActionRow("선택 위치 이동", FocusSelection);
            }
        }
        Toggle("좌표 스냅",_snap,()=>_snap=!_snap);
        ActionRow("상세 설정",ShowWorkspace);
        return rows;
    }
    // Position edits are a single history transaction, even for multi-selection.
    // The dialog edits the selection centre when multiple objects are selected.
    private void EditSelectionCoordinate(bool editX)
    {
        if (!AllowLayer(Tool.Object) || Editing || _selection.Count == 0) return;
        var live = InspectorLiveObjects();
        var selected = _selection.FindAll(o => live.Contains(o));
        if (selected.Count == 0) return;
        // Capture original values before showing a modal dialog. A different
        // editor command can mutate objects while the dialog is open.
        var originalValues = new float[selected.Count];
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        for (int index = 0; index < selected.Count; index++)
        {
            var o = selected[index];
            float v = editX ? o.X : o.Y;
            if (!float.IsFinite(v)) { Say("Invalid object coordinate"); return; }
            originalValues[index] = v;
            min = Math.Min(min, v); max = Math.Max(max, v);
        }
        const decimal limit = 10000000m;
        double center = (double)min / 2 + (double)max / 2;
        if (!double.IsFinite(center) || center < -(double)limit || center > (double)limit)
        { Say("Coordinate out of range"); return; }
        decimal current = (decimal)center;
        if (current < -limit || current > limit) { Say("Coordinate out of range"); return; }
        using var dialog = new System.Windows.Forms.Form
        {
            Text = editX ? "위치 X" : "위치 Y", ClientSize = new Size(300, 110),
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen
        };
        var number = new System.Windows.Forms.NumericUpDown
        {
            Left = 12, Top = 12, Width = 270, Minimum = -limit, Maximum = limit,
            DecimalPlaces = 2, Increment = 0.5m, Value = current
        };
        var ok = new System.Windows.Forms.Button
        {
            Text = "적용", Left = 12, Top = 52,
            DialogResult = System.Windows.Forms.DialogResult.OK
        };
        dialog.Controls.Add(number); dialog.Controls.Add(ok); dialog.AcceptButton = ok;
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        double delta = (double)(number.Value - current);
        if (Math.Abs(delta) < 0.00001) return;
        // The dialog is modal: ensure its original selection is still live.
        var currentObjects = InspectorLiveObjects();
        if (_selection.Count != selected.Count ||
            selected.Exists(o => !currentObjects.Contains(o) || !_selection.Contains(o)))
        {
            Say("Selection changed while editing");
            return;
        }
        for (int index = 0; index < selected.Count; index++)
        {
            var o = selected[index];
            if ((editX ? o.X : o.Y) != originalValues[index])
            {
                Say("Object position changed while editing");
                return;
            }
        }
        var changes = new List<(MapObject Object, float Before, float After)>();
        foreach (var o in selected)
        {
            float before = editX ? o.X : o.Y;
            double next = before + delta;
            if (!double.IsFinite(next) || next < -(double)limit || next > (double)limit)
            { Say("Coordinate out of range"); return; }
            float after = (float)next;
            if (after != before) changes.Add((o, before, after));
        }
        if (changes.Count == 0) return;
        void Apply(bool redo)
        {
            foreach (var change in changes)
            {
                if (editX) change.Object.X = redo ? change.After : change.Before;
                else change.Object.Y = redo ? change.After : change.Before;
            }
            _sortedStale = true;
            _dirtyFile = true;
        }
        Apply(true);
        _history.Push(() => Apply(false), () => Apply(true), changes.Count * 24L);
        Say("Selection position updated");
    }

    // Absolute transform values are applied to every selected object as one undoable edit.
    private void EditSelectionTransform(bool rotation)
    {
        if (!AllowLayer(Tool.Object) || Editing || _selection.Count == 0) return;
        var live = InspectorLiveObjects();
        var selected = _selection.FindAll(o => live.Contains(o));
        if (selected.Count == 0) return;
        var originalValues = new float[selected.Count];
        for (int index = 0; index < selected.Count; index++)
        {
            var o = selected[index];
            float value = rotation ? o.Rotation : o.Scale;
            if (!float.IsFinite(value)) { Say("Invalid transform value"); return; }
            originalValues[index] = value;
        }
        float initial = originalValues[0];
        if (!float.IsFinite(initial)) { Say("Invalid transform value"); return; }
        decimal minimum = rotation ? -360m : 0.1m;
        decimal maximum = rotation ? 360m : 10m;
        // Check the float range before converting: decimal casts of very large
        // but finite map values throw OverflowException.
        decimal current = initial < (float)minimum ? minimum
            : initial > (float)maximum ? maximum : (decimal)initial;
        using var dialog = new System.Windows.Forms.Form
        {
            Text = rotation ? "회전 직접 입력" : "크기 직접 입력",
            ClientSize = new Size(300, 110),
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen
        };
        var number = new System.Windows.Forms.NumericUpDown
        {
            Left = 12, Top = 12, Width = 270, Minimum = minimum, Maximum = maximum,
            DecimalPlaces = 2, Increment = rotation ? 1m : 0.1m, Value = current
        };
        var apply = new System.Windows.Forms.Button
        {
            Text = "적용", Left = 12, Top = 52,
            DialogResult = System.Windows.Forms.DialogResult.OK
        };
        dialog.Controls.Add(number); dialog.Controls.Add(apply); dialog.AcceptButton = apply;
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        float target = (float)number.Value;
        if (rotation) target = (target % 360f + 360f) % 360f;
        // Revalidate after the modal dialog, before applying a history transaction.
        // A selection that changed while the dialog was open must not be edited.
        var currentObjects = InspectorLiveObjects();
        if (_selection.Count != selected.Count ||
            selected.Exists(o => !currentObjects.Contains(o) || !_selection.Contains(o)))
        {
            Say("Selection changed while editing");
            return;
        }
        for (int index = 0; index < selected.Count; index++)
        {
            var o = selected[index];
            if ((rotation ? o.Rotation : o.Scale) != originalValues[index])
            {
                Say("Object transform changed while editing");
                return;
            }
        }
        if (selected.TrueForAll(o => Math.Abs((rotation ? o.Rotation : o.Scale) - target) < 0.0001f)) return;
        ChangeSelection(o => rotation ? (target, o.Scale) : (o.Rotation, target));
        Say(rotation ? "Selection rotation updated" : "Selection scale updated");
    }

    private void InspectorNumber(string label, decimal min, decimal max, decimal value, Action<decimal> apply, int digits=0)
    {
        using var f = new System.Windows.Forms.Form { Text=label, ClientSize=new Size(300,110), StartPosition=System.Windows.Forms.FormStartPosition.CenterScreen };
        var n = new System.Windows.Forms.NumericUpDown { Left=12,Top=12,Width=270,Minimum=min,Maximum=max,DecimalPlaces=digits,Value=Math.Clamp(value,min,max) };
        var ok = new System.Windows.Forms.Button { Text="적용",Left=12,Top=52,DialogResult=System.Windows.Forms.DialogResult.OK };
        f.Controls.Add(n); f.Controls.Add(ok); f.AcceptButton=ok;
        if(f.ShowDialog()==System.Windows.Forms.DialogResult.OK) apply(n.Value);
    }
    private int _inspectorScroll;
    private int InspectorHeight => (MiniActive ? MiniTop : ContentBottom)-InspectorTop;
    // The 36-pixel header is followed by complete 30-pixel rows.
    private int InspectorCapacity => Math.Max(0, (InspectorHeight - 36) / InspectorRowHeight);
    private int InspectorStart(int count) => Math.Clamp(_inspectorScroll,0,Math.Max(0,count-InspectorCapacity));
    private void ScrollInspector(float delta)
    {
        // Ignore invalid wheel deltas before rebuilding the selection rows.
        if (delta == 0 || float.IsNaN(delta) || float.IsInfinity(delta))
            return;

        int count = InspectorRows().Count;
        int capacity = InspectorCapacity;
        int maximumStart = Math.Max(0, count - capacity);
        // Bound large wheel events before converting to int.
        int steps = (int)Math.Ceiling(Math.Min(10f, Math.Abs(delta)));
        int direction = delta < 0 ? 1 : -1;
        _inspectorScroll = Math.Clamp(
            InspectorStart(count) + direction * steps, 0, maximumStart);
    }
    private void ClickInspector()
    {
        if(Editing || _panning) return;
        if (!OverInspector()) return;
        var rows=InspectorRows(); int y=(int)MouseState.Position.Y-InspectorTop-36;
        if(y<0) { ToggleLayerTab(); return; } int i=y/InspectorRowHeight+InspectorStart(rows.Count); if(i<0 || i>=rows.Count || y/InspectorRowHeight>=InspectorCapacity)return;
        var r=rows[i]; float x=MouseState.Position.X-InspectorX;
        try { if(x>=InspectorWidth-28 && r.Plus!=null)r.Plus(); else if(x>=InspectorWidth-56 && x<InspectorWidth-28 && r.Minus!=null)r.Minus(); else if(x<InspectorWidth-56 || (r.Minus==null && r.Plus==null))r.Edit?.Invoke(); } catch(Exception ex){Say(ex.Message);}
    }
    private void EnsureInspectorSurface(int width, int height)
    {
        if (_inspectorBitmap != null && _inspectorGraphics != null &&
            _inspectorBitmap.Width == width && _inspectorBitmap.Height == height)
            return;

        // Allocate the replacement before releasing the current surface.
        // If Bitmap or Graphics construction fails, keep the old pair intact
        // so the next frame can retry without leaving a half-initialized pair.
        Bitmap? replacementBitmap = null;
        Graphics? replacementGraphics = null;
        try
        {
            replacementBitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            replacementGraphics = Graphics.FromImage(replacementBitmap);

            var oldGraphics = _inspectorGraphics;
            var oldBitmap = _inspectorBitmap;
            _inspectorBitmap = replacementBitmap;
            _inspectorGraphics = replacementGraphics;
            replacementBitmap = null;
            replacementGraphics = null;
            _inspectorCache = null;

            // The replacement is already installed. Disposal of an old GDI
            // object must not abort the new surface or suppress its first draw.
            // Dispose both independently, even if one has become invalid.
            try { oldGraphics?.Dispose(); }
            catch (Exception) { /* The new Graphics is already active. */ }
            try { oldBitmap?.Dispose(); }
            catch (Exception) { /* The new Bitmap is already active. */ }
        }
        finally
        {
            replacementGraphics?.Dispose();
            replacementBitmap?.Dispose();
        }
    }

    // Length-prefixed fields avoid ambiguous cache keys when labels or values
    // contain separators such as ':' and '|'. Only visible rows affect pixels.
    private static void AppendInspectorKeyField(StringBuilder key, string value)
    {
        key.Append(value.Length).Append(':').Append(value);
    }

    private string InspectorRenderKey(List<InspectorRow> rows, int start, int width, int height)
    {
        var key = _inspectorKeyBuilder;
        key.Clear();
        key.Append(width).Append('|').Append(height).Append('|').Append((int)_tool)
            .Append('|').Append(_layerTab).Append('|').Append(start).Append('|');
        int end = Math.Min(rows.Count, start + InspectorCapacity);
        key.Append(end - start).Append('|');
        for (int i = start; i < end; i++)
        {
            var row = rows[i];
            AppendInspectorKeyField(key, row.Label);
            AppendInspectorKeyField(key, row.Value);
            key.Append(row.Minus != null ? '-' : ' ')
                .Append(row.Plus != null ? '+' : ' ')
                .Append(row.Edit != null ? 'E' : ' ').Append(';');
        }
        return key.ToString();
    }

    private void DrawInspector(Batch b)
    {
        if(!InspectorActive)return;
        // The GDI row background uses (InspectorWidth - 8), and the header
        // consumes 36 pixels. Do not create or upload invalid/tiny surfaces
        // while the editor is being resized or the panel is collapsed.
        int width = InspectorWidth;
        int height = InspectorHeight;
        if (width <= 8 || height < 66) return;
        var rows = InspectorRows();
        int start = InspectorStart(rows.Count);
        string key = InspectorRenderKey(rows, start, width, height);
        if(_inspectorCache!=key || _inspectorTexture==0)
        {
            b.Flush();
            EnsureInspectorDrawingResources();
            EnsureInspectorSurface(width, height);
            var bmp = _inspectorBitmap!;
            var g = _inspectorGraphics!;
            // A failed GDI redraw must not leave a previously uploaded texture
            // advertised as current. Retain the surface for a later retry.
            try
            {
                var font = _inspectorBodyFont!;
                var title = _inspectorTitleFont!;
                var fg = _inspectorTextBrush!;
                var bg = _inspectorRowBrush!;
                var fmt = _inspectorTextFormat!;
                g.Clear(Color.FromArgb(30,35,43));
                g.DrawString(_layerTab ? "레이어  /  속성 전환" : "속성  /  레이어 전환", title, fg, 8, 8);
                for (int j = 0; j < InspectorCapacity && start + j < rows.Count; j++)
                {
                    var r = rows[start + j];
                    int y = 36 + j * InspectorRowHeight;
                    g.FillRectangle(bg, 4, y, width - 8, 28);
                    g.DrawString(r.Label, font, fg, new RectangleF(8, y + 5, 104, 23), fmt);
                    g.DrawString(r.Value, font, fg,
                        new RectangleF(114, y + 5, Math.Max(0, r.Minus != null ? width - 172 : width - 120), 23), fmt);
                    if (r.Minus != null) g.DrawString("−", title, fg, width - 53, y + 2);
                    if (r.Plus != null) g.DrawString("+", title, fg, width - 25, y + 2);
                }
            }
            catch
            {
                _inspectorCache = null;
                throw;
            }
            // Reuse the existing GPU allocation while panel dimensions are unchanged.
            // TexImage2D on every property change can cause unnecessary driver allocation.
            bool newTexture = _inspectorTexture == 0;
            // Capture caller state before creating a texture, so a failed upload
            // can be retried without leaving an orphaned GL resource.
            // Preserve the caller's GL texture binding and pixel-unpack state.
            // Other editor renderers may share the same OpenGL context.
            // Capture all caller state before changing GL bindings. If a context
            // is lost during capture, invalidate the cache and retry next frame.
            int previousTexture, previousAlignment, previousRowLength;
            int previousSkipPixels, previousSkipRows, previousUnpackBuffer;
            try
            {
                GL.GetInteger(GetPName.TextureBinding2D, out previousTexture);
                GL.GetInteger(GetPName.UnpackAlignment, out previousAlignment);
                GL.GetInteger(GetPName.UnpackRowLength, out previousRowLength);
                GL.GetInteger(GetPName.UnpackSkipPixels, out previousSkipPixels);
                GL.GetInteger(GetPName.UnpackSkipRows, out previousSkipRows);
                GL.GetInteger(GetPName.PixelUnpackBufferBinding, out previousUnpackBuffer);
            }
            catch
            {
                _inspectorCache = null;
                _inspectorTextureWidth = 0;
                _inspectorTextureHeight = 0;
                throw;
            }
            bool uploadFailed = false;
            try
            {
                if (newTexture)
                {
                    _inspectorTexture = GL.GenTexture();
                    if (_inspectorTexture == 0)
                        throw new InvalidOperationException("Inspector texture creation failed.");
                }
                GL.BindTexture(TextureTarget.Texture2D, _inspectorTexture);
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
                GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, 0);
                GL.PixelStore(PixelStoreParameter.UnpackSkipRows, 0);
                var bits = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    if (newTexture || _inspectorTextureWidth != bmp.Width || _inspectorTextureHeight != bmp.Height)
                    {
                        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba,
                            bmp.Width, bmp.Height, 0, OpenTK.Graphics.OpenGL4.PixelFormat.Bgra,
                            PixelType.UnsignedByte, bits.Scan0);
                        _inspectorTextureWidth = bmp.Width;
                        _inspectorTextureHeight = bmp.Height;
                    }
                    else
                    {
                        GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,
                            bmp.Width, bmp.Height, OpenTK.Graphics.OpenGL4.PixelFormat.Bgra,
                            PixelType.UnsignedByte, bits.Scan0);
                    }
                }
                finally { bmp.UnlockBits(bits); }
                if (newTexture)
                {
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                }
                _inspectorCache = key;
            }
            catch
            {
                uploadFailed = true;
                // Do not advertise partially uploaded pixels as a valid cache.
                // Force a full upload on the next draw, even for an old texture.
                _inspectorCache = null;
                _inspectorTextureWidth = 0;
                _inspectorTextureHeight = 0;
                if (newTexture && _inspectorTexture != 0)
                {
                    // A failed cleanup must not hide the original upload error.
                    int failedTexture = _inspectorTexture;
                    _inspectorTexture = 0;
                    try { GL.DeleteTexture(failedTexture); }
                    catch { /* The context may already be unavailable. */ }
                }
                throw;
            }
            finally
            {
                // Attempt every restoration independently. A lost GL context may
                // reject one call, but that must not prevent the remaining calls.
                // When upload already failed, preserve its original exception.
                Exception? restoreFailure = null;
                try { GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, previousSkipPixels); }
                catch (Exception ex) { restoreFailure ??= ex; }
                try { GL.PixelStore(PixelStoreParameter.UnpackSkipRows, previousSkipRows); }
                catch (Exception ex) { restoreFailure ??= ex; }
                try { GL.PixelStore(PixelStoreParameter.UnpackRowLength, previousRowLength); }
                catch (Exception ex) { restoreFailure ??= ex; }
                try { GL.PixelStore(PixelStoreParameter.UnpackAlignment, previousAlignment); }
                catch (Exception ex) { restoreFailure ??= ex; }
                try { GL.BindBuffer(BufferTarget.PixelUnpackBuffer, previousUnpackBuffer); }
                catch (Exception ex) { restoreFailure ??= ex; }
                try { GL.BindTexture(TextureTarget.Texture2D, previousTexture); }
                catch (Exception ex) { restoreFailure ??= ex; }
                if (restoreFailure != null)
                {
                    // A restore failure leaves the GL state uncertain. Reupload
                    // instead of reusing a possibly invalid texture cache.
                    _inspectorCache = null;
                    _inspectorTextureWidth = 0;
                    _inspectorTextureHeight = 0;
                    if (!uploadFailed)
                        throw new InvalidOperationException("Inspector OpenGL state restoration failed.", restoreFailure);
                }
            }
        }
        b.Texture(_inspectorTexture); b.Sprite(_cam.Width-width,InspectorTop,width,height,0,0,1,1,Color4.White); b.Texture(0);
    }
    private void DisposeInspector()
    {
        // Disposal must release CPU/GDI resources even if the GL context was lost.
        int textureToDelete = _inspectorTexture;
        _inspectorTexture = 0;
        try
        {
            if (textureToDelete != 0) GL.DeleteTexture(textureToDelete);
        }
        catch (Exception)
        {
            // A lost or already-disposed GL context cannot delete this texture.
            // Continue releasing managed resources rather than aborting cleanup.
        }
        _inspectorTextureWidth = 0;
        _inspectorTextureHeight = 0;
        _inspectorCache = null;
        // Release each GDI object independently. A single disposal failure
        // must not prevent the remaining resources from being released.
        var graphicsToDispose = _inspectorGraphics;
        var bitmapToDispose = _inspectorBitmap;
        _inspectorGraphics = null;
        _inspectorBitmap = null;
        try { graphicsToDispose?.Dispose(); }
        catch (Exception) { /* Continue cleanup. */ }
        try { bitmapToDispose?.Dispose(); }
        catch (Exception) { /* Continue cleanup. */ }
        _inspectorKeyBuilder.Clear();
        _inspectorRows.Clear();
        _inspectorLiveObjects.Clear();
        _editInspectorX = null;
        _editInspectorY = null;
        _editInspectorRotation = null;
        _editInspectorScale = null;
        var bodyFont = _inspectorBodyFont; _inspectorBodyFont = null;
        var titleFont = _inspectorTitleFont; _inspectorTitleFont = null;
        var textBrush = _inspectorTextBrush; _inspectorTextBrush = null;
        var rowBrush = _inspectorRowBrush; _inspectorRowBrush = null;
        var textFormat = _inspectorTextFormat; _inspectorTextFormat = null;
        try { bodyFont?.Dispose(); } catch (Exception) { /* Continue cleanup. */ }
        try { titleFont?.Dispose(); } catch (Exception) { /* Continue cleanup. */ }
        try { textBrush?.Dispose(); } catch (Exception) { /* Continue cleanup. */ }
        try { rowBrush?.Dispose(); } catch (Exception) { /* Continue cleanup. */ }
        try { textFormat?.Dispose(); } catch (Exception) { /* Continue cleanup. */ }
    }
}
