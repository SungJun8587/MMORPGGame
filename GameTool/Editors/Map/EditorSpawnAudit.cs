using System;
using System.Collections.Generic;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private readonly HashSet<SpawnArea> _spawnWarnings = new();
    private bool _spawnAuditOverlay = true, _protectSpawnCenter = true;
    private bool SpawnCenterValid(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 || x >= _map.WorldWidth || y >= _map.WorldHeight || _map.TileSize <= 0) return false;
        int tx = (int)(x / _map.TileSize), ty = (int)(y / _map.TileSize);
        return _map.InBounds(tx, ty) && !_map.IsCellBlocked(tx, ty);
    }
    private void AuditSpawns()
    {
        _spawnWarnings.Clear();
        var rows = new List<string>();
        var valid = new List<(int Index, SpawnArea Spawn)>();
        ulong total = 0;
        int blocked = 0, invalid = 0, edge = 0, partial = 0, skipped = 0;
        long budget = 2000000;
        void Warn(int i, SpawnArea s, string reason) { _spawnWarnings.Add(s); if (rows.Count < 10000) rows.Add($"#{i+1} ID {s.MonsterId} ({s.X:F1}, {s.Y:F1}): {reason}"); }
        for (int i = 0; i < _map.Spawns.Count; i++)
        {
            var s = _map.Spawns[i]; total += s.Count;
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Radius) || s.Radius <= 0 || s.Count == 0 || s.MonsterId == 0 || _map.TileSize <= 0 || s.X < 0 || s.Y < 0 || s.X >= _map.WorldWidth || s.Y >= _map.WorldHeight)
            { invalid++; Warn(i,s,"잘못된 위치/반경/수량/ID"); continue; }
            valid.Add((i,s));
            if (!SpawnCenterValid(s.X,s.Y)) { blocked++; Warn(i,s,"중심 충돌"); }
            double r = s.Radius, t = _map.TileSize;
            if (s.X-r < 0 || s.Y-r < 0 || s.X+r > _map.WorldWidth || s.Y+r > _map.WorldHeight) { edge++; Warn(i,s,"반경이 맵 경계를 초과"); }
            int x0=(int)Math.Max(0,Math.Floor((s.X-r)/t)), y0=(int)Math.Max(0,Math.Floor((s.Y-r)/t));
            int x1=(int)Math.Min(_map.Width-1,Math.Floor((s.X+r)/t)), y1=(int)Math.Min(_map.Height-1,Math.Floor((s.Y+r)/t));
            long cells=(long)(x1-x0+1)*(y1-y0+1);
            if(cells>budget) { skipped++; continue; } budget-=cells;
            bool hit=false;
            for(int y=y0;y<=y1&&!hit;y++) for(int x=x0;x<=x1;x++)
            {
                if(!_map.IsCellBlocked(x,y)) continue;
                double dx=s.X-Math.Clamp((double)s.X,x*t,(x+1)*t), dy=s.Y-Math.Clamp((double)s.Y,y*t,(y+1)*t);
                if(dx*dx+dy*dy<r*r) { hit=true; break; }
            }
            if(hit) { partial++; Warn(i,s,"반경 내부 충돌 셀 존재"); }
        }
        valid.Sort((a,b)=>((double)a.Spawn.X-a.Spawn.Radius).CompareTo((double)b.Spawn.X-b.Spawn.Radius));
        long pairs=0, comparisons=0; bool truncated=false;
        for(int i=0;i<valid.Count&&!truncated;i++) for(int j=i+1;j<valid.Count;j++)
        {
            var a=valid[i]; var b=valid[j];
            if((double)b.Spawn.X-b.Spawn.Radius >= (double)a.Spawn.X+a.Spawn.Radius) break;
            if(++comparisons>1000000) { truncated=true; break; }
            double dx=(double)a.Spawn.X-b.Spawn.X,dy=(double)a.Spawn.Y-b.Spawn.Y,r=(double)a.Spawn.Radius+b.Spawn.Radius;
            if(dx*dx+dy*dy>=r*r) continue;
            pairs++; _spawnWarnings.Add(a.Spawn); _spawnWarnings.Add(b.Spawn);
            if(rows.Count<10000) rows.Add($"#{a.Index+1} / #{b.Index+1}: 반경 중첩");
        }
        _showSpawns=true; _spawnAuditOverlay=true;
        using var form=new Form { Text="스폰 검증 결과", Width=800, Height=600, StartPosition=FormStartPosition.CenterScreen };
        var summary=new Label { Dock=DockStyle.Top, Height=100, Text=$"Zone {_map.ZoneId} | 스폰 {_map.Spawns.Count:N0}개 | 설정 몬스터 {total:N0}마리\n잘못된 데이터 {invalid} / 중심 충돌 {blocked} / 경계 초과 {edge} / 반경 충돌 {partial}\n중첩 쌍 {pairs:N0}{(truncated?" (부분 검사)":"")} / 반경 검사 생략 {skipped}\n중첩은 참고 정보이며 실제 생성 실패를 의미하지 않습니다. 편집 후 다시 검사하세요. 상세 목록 최대 10,000건." };
        var list=new ListBox { Dock=DockStyle.Fill, HorizontalScrollbar=true };
        list.Items.AddRange(rows.ToArray());
        form.Controls.Add(list); form.Controls.Add(summary); form.ShowDialog();
        Say($"스폰 검증: {_spawnWarnings.Count}개 표시 (편집 후 재검사)");
    }
}
