using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Forms;
using Game.MapCore;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private int _objectRandomSeed = 12345;
    private void RandomizeObjects()
    {
        if (Editing || _panning || !AllowLayer(Tool.Object)) return;
        var selected = new HashSet<MapObject>(_selection);
        var objects = _map.Objects.Where(selected.Contains).Distinct().ToArray();
        if (objects.Length == 0) { Say("오브젝트를 먼저 선택하세요"); return; }
        using var form = new Form { Text="오브젝트 랜덤 배치", Width=510, Height=420, StartPosition=FormStartPosition.CenterScreen, MinimizeBox=false, MaximizeBox=false };
        var panel = new FlowLayoutPanel { Dock=DockStyle.Fill, FlowDirection=FlowDirection.TopDown, WrapContents=false, AutoScroll=true, Padding=new Padding(12) };
        NumericUpDown Field(string label, decimal min, decimal max, decimal value, int digits=0)
        {
            var row=new FlowLayoutPanel { Width=450, Height=34 };
            row.Controls.Add(new Label { Text=label, Width=260, TextAlign=System.Drawing.ContentAlignment.MiddleLeft });
            var n=new NumericUpDown { Minimum=min, Maximum=max, Value=value, DecimalPlaces=digits, Width=130, Increment=digits==0?1m:.1m };
            row.Controls.Add(n); panel.Controls.Add(row); return n;
        }
        var seed=Field("랜덤 시드",int.MinValue,int.MaxValue,_objectRandomSeed);
        var offset=Field("최대 위치 이동 거리 (월드 단위)",0,10000,8,1);
        var rotation=Field("회전 변화 범위 (±도)",0,180,20);
        var minScale=Field("최소 절대 크기",.1m,10m,.8m,2);
        var maxScale=Field("최대 절대 크기",.1m,10m,1.2m,2);
        var spacing=Field("최소 기준점 간격 (월드 단위)",0,10000,8,1);
        var protect=new CheckBox { Text="충돌 셀 배치 금지", Checked=true, AutoSize=true }; panel.Controls.Add(protect);
        var ok=new Button { Text="적용", DialogResult=DialogResult.OK, Width=100 }; panel.Controls.Add(ok); form.AcceptButton=ok; form.Controls.Add(panel);
        if(form.ShowDialog()!=DialogResult.OK) return;
        if(minScale.Value>maxScale.Value) { Say("최소 크기가 최대 크기보다 큽니다"); return; }
        if(_map.TileSize<=0) { Say("잘못된 타일 크기"); return; }
        var before=objects.Select(o=>(X:o.X,Y:o.Y,Rotation:o.Rotation,Scale:o.Scale)).ToArray();
        if(before.Any(v=>!float.IsFinite(v.X)||!float.IsFinite(v.Y)||!float.IsFinite(v.Rotation)||!float.IsFinite(v.Scale))) { Say("잘못된 오브젝트 속성"); return; }
        var after=before.ToArray();
        var rng=new Random((int)seed.Value);
        float gap=(float)spacing.Value, distance=(float)offset.Value;
        // Spatial hash: only nearby buckets need to be checked.
        var buckets=new Dictionary<(long,long),List<(float X,float Y)>>();
        (long,long) Key(float x,float y)=>((long)Math.Floor(x/Math.Max(gap,1f)),(long)Math.Floor(y/Math.Max(gap,1f)));
        void Add(float x,float y) { if(gap<=0||!float.IsFinite(x)||!float.IsFinite(y))return; var k=Key(x,y); if(!buckets.TryGetValue(k,out var list)) buckets[k]=list=new(); list.Add((x,y)); }
        bool Fits(float x,float y)
        {
            if(!float.IsFinite(x)||!float.IsFinite(y)||x<0||y<0||x>=_map.WorldWidth||y>=_map.WorldHeight)return false;
            int tx=(int)(x/_map.TileSize),ty=(int)(y/_map.TileSize);
            if(tx<0||ty<0||tx>=_map.Width||ty>=_map.Height)return false;
            if(protect.Checked&&_map.Blocked[ty*_map.Width+tx]!=0)return false;
            if(gap<=0)return true;
            var (kx,ky)=Key(x,y);
            for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++)
                if(buckets.TryGetValue((kx+dx,ky+dy),out var list))foreach(var p in list)
                    if((double)(x-p.X)*(x-p.X)+(double)(y-p.Y)*(y-p.Y)<(double)gap*gap)return false;
            return true;
        }
        foreach(var o in _map.Objects)if(!selected.Contains(o))Add(o.X,o.Y);
        for(int i=0;i<objects.Length;i++)
        {
            var v=before[i]; bool found=false;
            for(int attempt=0;attempt<64;attempt++)
            {
                double angle=rng.NextDouble()*Math.PI*2, radius=Math.Sqrt(rng.NextDouble())*distance;
                float x=v.X+(float)(Math.Cos(angle)*radius),y=v.Y+(float)(Math.Sin(angle)*radius);
                if(!Fits(x,y))continue;
                v.X=x;v.Y=y;found=true;break;
            }
            if(!found){Say($"랜덤 배치 취소: {i+1}번째 오브젝트 공간 부족");return;}
            v.Rotation=((v.Rotation+(float)((rng.NextDouble()*2-1)*(double)rotation.Value))%360+360)%360;
            v.Scale=(float)((double)minScale.Value+rng.NextDouble()*(double)(maxScale.Value-minScale.Value));
            after[i]=v;Add(v.X,v.Y);
        }
        _objectRandomSeed=(int)seed.Value;
        if(before.SequenceEqual(after)){Say("변경 사항 없음");return;}
        void Apply((float X,float Y,float Rotation,float Scale)[] values)
        {
            for(int i=0;i<objects.Length;i++){var o=objects[i];var v=values[i];o.X=v.X;o.Y=v.Y;o.Rotation=v.Rotation;o.Scale=v.Scale;}
            _sortedStale=true;_dirtyFile=true;
        }
        Apply(after);_history.Push(()=>Apply(before),()=>Apply(after), objects.Length * 48L);Say($"랜덤 배치 완료: {objects.Length}개 / seed {_objectRandomSeed}");
    }
    private void ConfigureForestSeed()
    {
        if(Editing||_panning)return;
        using var f=new Form { Text="숲 브러시 시드", Width=340, Height=150, StartPosition=FormStartPosition.CenterScreen };
        var p=new FlowLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(10) };
        var n=new NumericUpDown { Minimum=int.MinValue,Maximum=int.MaxValue,Value=_forestSeed,Width=160 };
        var b=new Button { Text="적용",DialogResult=DialogResult.OK };p.Controls.Add(n);p.Controls.Add(b);f.Controls.Add(p);f.AcceptButton=b;
        if(f.ShowDialog()==DialogResult.OK){_forestSeed=(int)n.Value;Say($"Forest seed: {_forestSeed}");}
    }
}
