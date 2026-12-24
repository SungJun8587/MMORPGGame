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
        using var form = new Form { Text="오브젝트 랜덤 배치", Width=540, Height=520, StartPosition=FormStartPosition.CenterScreen, MinimizeBox=false, MaximizeBox=false };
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
        var attempts=Field("오브젝트당 최대 배치 시도",1,4096,128);
        var keepRotation=new CheckBox { Text="기존 회전 유지", Checked=false, AutoSize=true }; panel.Controls.Add(keepRotation);
        var keepScale=new CheckBox { Text="기존 크기 유지", Checked=false, AutoSize=true }; panel.Controls.Add(keepScale);
        var preview=new CheckBox { Text="적용 전 변경 내용 확인", Checked=true, AutoSize=true }; panel.Controls.Add(preview);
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
            for(int attempt=0;attempt<(int)attempts.Value;attempt++)
            {
                double angle=rng.NextDouble()*Math.PI*2, radius=Math.Sqrt(rng.NextDouble())*distance;
                float x=v.X+(float)(Math.Cos(angle)*radius),y=v.Y+(float)(Math.Sin(angle)*radius);
                if(!Fits(x,y))continue;
                v.X=x;v.Y=y;found=true;break;
            }
            if(!found){Say($"랜덤 배치 취소: {i+1}번째 오브젝트 공간 부족");return;}
            if (!keepRotation.Checked)
                v.Rotation=((v.Rotation+(float)((rng.NextDouble()*2-1)*(double)rotation.Value))%360+360)%360;
            if (!keepScale.Checked)
                v.Scale=(float)((double)minScale.Value+rng.NextDouble()*(double)(maxScale.Value-minScale.Value));
            after[i]=v;Add(v.X,v.Y);
        }
        if(before.SequenceEqual(after)){Say("변경 사항 없음");return;}
        if (preview.Checked)
        {
            double totalMove=0, maxMove=0;
            for(int i=0;i<before.Length;i++)
            {
                double dx=after[i].X-before[i].X, dy=after[i].Y-before[i].Y;
                double moved=Math.Sqrt(dx*dx+dy*dy);
                totalMove+=moved; maxMove=Math.Max(maxMove,moved);
            }
            var confirm=MessageBox.Show(
                $"대상: {objects.Length:N0}개\n시드: {(int)seed.Value}\n최소 간격: {gap:0.##}\n"+
                $"평균 이동: {totalMove/objects.Length:0.##}\n최대 이동: {maxMove:0.##}\n"+
                $"회전 유지: {(keepRotation.Checked ? "예" : "아니요")}\n크기 유지: {(keepScale.Checked ? "예" : "아니요")}\n\n적용하시겠습니까?",
                "오브젝트 배치 미리보기", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if(confirm!=DialogResult.Yes) { Say("랜덤 배치 취소"); return; }
        }
        _objectRandomSeed=(int)seed.Value;
        void Apply((float X,float Y,float Rotation,float Scale)[] values)
        {
            for(int i=0;i<objects.Length;i++){var o=objects[i];var v=values[i];o.X=v.X;o.Y=v.Y;o.Rotation=v.Rotation;o.Scale=v.Scale;}
            _sortedStale=true;_dirtyFile=true;
        }
        Apply(after);_history.Push(()=>Apply(before),()=>Apply(after), objects.Length * 48L);Say($"랜덤 배치 완료: {objects.Length}개 / seed {_objectRandomSeed}");
    }
    private bool _forestConfirmBeforeApply = true;
    private int _forestMaximumObjects = 2500;
    private bool _forestBambooOnly;
    private decimal _forestExistingClearance = 0m;
    private decimal _forestSpawnClearance = 0m;
    private decimal _forestMinimumSpacing = 0m;

    // User presets are stored outside the repository and never change map data on load.
    private sealed class ForestPlacementPreset
    {
        public decimal Density { get; set; }
        public int MaximumObjects { get; set; }
        public bool BambooOnly { get; set; }
        public decimal ExistingClearance { get; set; }
        public decimal SpawnClearance { get; set; }
        public decimal MinimumSpacing { get; set; }
        public bool ConfirmBeforeApply { get; set; }
    }

    private static string ForestPresetPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MMORPGGame", "GameTool", "ForestPlacementPreset.json");

    private void ConfigureForestPlacement()
    {
        if (Editing || _panning) return;
        using var form = new Form
        {
            Text = "숲 자동 배치 설정", Width = 510, Height = 500,
            StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(14),
            ColumnCount = 2, RowCount = 11
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        var density = new NumericUpDown
        {
            Minimum = .25m, Maximum = 12m, DecimalPlaces = 2,
            Increment = .25m, Value = (decimal)_forestDensity, Dock = DockStyle.Fill
        };
        var maximum = new NumericUpDown
        {
            Minimum = 1, Maximum = 100000, Value = _forestMaximumObjects,
            Increment = 100, Dock = DockStyle.Fill
        };
        var bamboo = new CheckBox { Text = "대나무 템플릿만 배치 (이름에 bamboo 또는 대나무 포함)", Checked = _forestBambooOnly, AutoSize = true };
        var clearance = new NumericUpDown { Minimum = 0, Maximum = 500, DecimalPlaces = 1, Increment = 1, Value = _forestExistingClearance, Dock = DockStyle.Fill };
        var spawnClearance = new NumericUpDown { Minimum = 0, Maximum = 500, DecimalPlaces = 1, Increment = 1, Value = _forestSpawnClearance, Dock = DockStyle.Fill };
        var spacing = new NumericUpDown { Minimum = 0, Maximum = 500, DecimalPlaces = 1, Increment = 1, Value = _forestMinimumSpacing, Dock = DockStyle.Fill };
        var preset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        preset.Items.AddRange(new object[] { "사용자 설정", "대나무 숲 - 듬성", "대나무 숲 - 보통", "대나무 숲 - 빽빽" });
        preset.SelectedIndex = 0;
        preset.SelectedIndexChanged += (_, _) =>
        {
            if (preset.SelectedIndex == 0) return;
            bamboo.Checked = true;
            density.Value = preset.SelectedIndex switch { 1 => 1.0m, 2 => 2.5m, _ => 5.0m };
            spacing.Value = preset.SelectedIndex switch { 1 => 12m, 2 => 7m, _ => 3m };
            clearance.Value = preset.SelectedIndex switch { 1 => 8m, 2 => 5m, _ => 3m };
            spawnClearance.Value = 8m;
        };
        var confirm = new CheckBox
        {
            Text = "배치 전 예상 결과 확인", Checked = _forestConfirmBeforeApply,
            AutoSize = true
        };
        layout.Controls.Add(new Label { Text = "배치 프리셋", AutoSize = true }, 0, 0);
        layout.Controls.Add(preset, 1, 0);
        layout.Controls.Add(new Label { Text = "숲 밀도", AutoSize = true }, 0, 1);
        layout.Controls.Add(density, 1, 1);
        layout.Controls.Add(new Label { Text = "1회 최대 생성 오브젝트", AutoSize = true }, 0, 2);
        layout.Controls.Add(maximum, 1, 2);
        layout.Controls.Add(bamboo, 0, 3);
        layout.SetColumnSpan(bamboo, 2);
        layout.Controls.Add(new Label { Text = "기존 오브젝트 보호 거리", AutoSize = true }, 0, 4);
        layout.Controls.Add(clearance, 1, 4);
        layout.Controls.Add(new Label { Text = "몬스터 스폰 중심 보호 거리", AutoSize = true }, 0, 5);
        layout.Controls.Add(spawnClearance, 1, 5);
        layout.Controls.Add(new Label { Text = "신규 오브젝트 최소 간격", AutoSize = true }, 0, 6);
        layout.Controls.Add(spacing, 1, 6);
        layout.Controls.Add(confirm, 0, 7);
        layout.SetColumnSpan(confirm, 2);
        var note = new Label
        {
            Text = "숲 도구(6)에서 영역을 드래그하여 배치합니다. " +
                   "충돌 및 배치 가능 여부는 기존 ForestFill 규칙을 따릅니다.",
            AutoSize = true, MaximumSize = new System.Drawing.Size(360, 0)
        };
        layout.Controls.Add(note, 0, 8);
        layout.SetColumnSpan(note, 2);
        var storage = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var savePreset = new Button { Text = "현재 설정 저장", AutoSize = true };
        var loadPreset = new Button { Text = "저장된 설정 불러오기", AutoSize = true };
        storage.Controls.Add(savePreset);
        storage.Controls.Add(loadPreset);
        layout.Controls.Add(storage, 0, 9);
        layout.SetColumnSpan(storage, 2);
        savePreset.Click += (_, _) =>
        {
            try
            {
                var settings = new ForestPlacementPreset
                {
                    Density = density.Value, MaximumObjects = (int)maximum.Value,
                    BambooOnly = bamboo.Checked, ExistingClearance = clearance.Value,
                    SpawnClearance = spawnClearance.Value, MinimumSpacing = spacing.Value,
                    ConfirmBeforeApply = confirm.Checked
                };
                string path = ForestPresetPath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                string temp = path + ".tmp";
                System.IO.File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(settings,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                System.IO.File.Move(temp, path, true);
                MessageBox.Show(form, "설정을 저장했습니다.\n" + path, "숲 배치 프리셋");
            }
            catch (Exception ex) { MessageBox.Show(form, ex.Message, "설정 저장 실패"); }
        };
        loadPreset.Click += (_, _) =>
        {
            try
            {
                var settings = System.Text.Json.JsonSerializer.Deserialize<ForestPlacementPreset>(
                    System.IO.File.ReadAllText(ForestPresetPath));
                if (settings == null || settings.Density < density.Minimum || settings.Density > density.Maximum ||
                    settings.MaximumObjects < maximum.Minimum || settings.MaximumObjects > maximum.Maximum ||
                    settings.ExistingClearance < clearance.Minimum || settings.ExistingClearance > clearance.Maximum ||
                    settings.SpawnClearance < spawnClearance.Minimum || settings.SpawnClearance > spawnClearance.Maximum ||
                    settings.MinimumSpacing < spacing.Minimum || settings.MinimumSpacing > spacing.Maximum)
                    throw new InvalidOperationException("저장된 프리셋 값이 허용 범위를 벗어났습니다.");
                preset.SelectedIndex = 0;
                density.Value = settings.Density;
                maximum.Value = settings.MaximumObjects;
                bamboo.Checked = settings.BambooOnly;
                clearance.Value = settings.ExistingClearance;
                spawnClearance.Value = settings.SpawnClearance;
                spacing.Value = settings.MinimumSpacing;
                confirm.Checked = settings.ConfirmBeforeApply;
                MessageBox.Show(form, "설정을 불러왔습니다. 적용 버튼을 눌러 확정하세요.", "숲 배치 프리셋");
            }
            catch (Exception ex) { MessageBox.Show(form, ex.Message, "설정 불러오기 실패"); }
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(new Button { Text = "적용", DialogResult = DialogResult.OK, Width = 80 });
        buttons.Controls.Add(new Button { Text = "취소", DialogResult = DialogResult.Cancel, Width = 80 });
        layout.Controls.Add(buttons, 0, 10);
        layout.SetColumnSpan(buttons, 2);
        form.Controls.Add(layout);
        form.AcceptButton = (Button)buttons.Controls[0];
        form.CancelButton = (Button)buttons.Controls[1];
        if (form.ShowDialog() != DialogResult.OK) return;
        _forestBambooOnly = bamboo.Checked;
        _forestExistingClearance = clearance.Value;
        _forestSpawnClearance = spawnClearance.Value;
        _forestMinimumSpacing = spacing.Value;
        _forestDensity = (float)density.Value;
        _forestMaximumObjects = (int)maximum.Value;
        _forestConfirmBeforeApply = confirm.Checked;
        Say($"숲 배치 설정: 밀도 {_forestDensity:0.##}, 최대 {_forestMaximumObjects}개");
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
