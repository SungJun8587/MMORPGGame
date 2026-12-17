using System;
using System.Linq;
using Game.MapCore;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private enum GroupAction { AlignX, AlignY, DistributeX, DistributeY, RotateCW, RotateCCW, Snap, ScaleUp, ScaleDown }
    private void ArrangeObjects(GroupAction action)
    {
        if (Editing || _panning || !AllowLayer(Tool.Object)) return;
        var objects = _selection.Where(o => _map.Objects.Contains(o)).Distinct().ToArray();
        int minimum = action is GroupAction.DistributeX or GroupAction.DistributeY ? 3 : action == GroupAction.Snap ? 1 : 2;
        if (objects.Length < minimum) { Say($"오브젝트 {minimum}개 이상 선택하세요"); return; }
        var before = objects.Select(o => (X:o.X,Y:o.Y,Rotation:o.Rotation,Scale:o.Scale)).ToArray();
        if (before.Any(v => !float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Rotation) || !float.IsFinite(v.Scale))) { Say("잘못된 오브젝트 좌표 또는 속성"); return; }
        var after = before.ToArray();
        float cx = (float)before.Average(v => (double)v.X), cy = (float)before.Average(v => (double)v.Y);
        if (action is GroupAction.DistributeX or GroupAction.DistributeY)
        {
            bool x = action == GroupAction.DistributeX;
            var order = Enumerable.Range(0, objects.Length).OrderBy(i => x ? before[i].X : before[i].Y).ThenBy(i=>i).ToArray();
            float lo = x ? before[order[0]].X : before[order[0]].Y;
            float hi = x ? before[order[^1]].X : before[order[^1]].Y;
            for (int rank=1; rank<order.Length-1; rank++)
            {
                int i=order[rank]; float p=lo+(hi-lo)*rank/(order.Length-1);
                if(x) after[i].X=p; else after[i].Y=p;
            }
        }
        else for(int i=0;i<after.Length;i++)
        {
            var v=before[i]; float dx=v.X-cx, dy=v.Y-cy;
            switch(action)
            {
                case GroupAction.AlignX: v.X=cx; break;
                case GroupAction.AlignY: v.Y=cy; break;
                case GroupAction.RotateCW: v.X=cx-dy; v.Y=cy+dx; v.Rotation=((v.Rotation+90)%360+360)%360; break;
                case GroupAction.RotateCCW: v.X=cx+dy; v.Y=cy-dx; v.Rotation=((v.Rotation-90)%360+360)%360; break;
                case GroupAction.Snap:
                    float step=_map.TileSize*.5f; if(step<=0) return;
                    v.X=MathF.Round(v.X/step)*step; v.Y=MathF.Round(v.Y/step)*step; break;
                case GroupAction.ScaleUp:
                case GroupAction.ScaleDown:
                    float factor=action==GroupAction.ScaleUp?1.1f:1f/1.1f;
                    v.X=cx+dx*factor; v.Y=cy+dy*factor; v.Scale*=factor; break;
            }
            after[i]=v;
        }
        if(after.Any(v=>!float.IsFinite(v.X)||!float.IsFinite(v.Y)||!float.IsFinite(v.Rotation)||!float.IsFinite(v.Scale)||v.X<0||v.Y<0||v.X>_map.WorldWidth||v.Y>_map.WorldHeight||v.Scale<.1f||v.Scale>10f))
        { Say("그룹 편집 취소: 맵 경계 또는 크기 제한 초과"); return; }
        if(before.SequenceEqual(after)) { Say("변경 사항 없음"); return; }
        void Apply((float X,float Y,float Rotation,float Scale)[] values)
        {
            for(int i=0;i<objects.Length;i++) { var o=objects[i]; var v=values[i]; o.X=v.X; o.Y=v.Y; o.Rotation=v.Rotation; o.Scale=v.Scale; }
            _sortedStale=true; _dirtyFile=true;
        }
        Apply(after); _history.Push(()=>Apply(before),()=>Apply(after), objects.Length * 48L);
        Say($"그룹 편집 완료: {objects.Length}개");
    }
}
