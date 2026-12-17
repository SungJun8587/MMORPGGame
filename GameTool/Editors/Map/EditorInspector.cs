using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private bool _inspectorVisible = true;
    private int _inspectorTexture;
    private string? _inspectorCache;
    private const int InspectorRowHeight = 30;
    private int InspectorWidth => Math.Min(_layoutRight, _cam.Width / 3);
    private int InspectorTop => (_toolbarVisible ? ToolbarBottom : 0) + 4;
    private int InspectorX => _cam.Width - InspectorWidth;
    private bool InspectorActive => _inspectorVisible && !_atlasPanel && _cam.Width >= 800 && ContentBottom >= InspectorTop + 310;
    private bool OverInspector() => InspectorActive && MouseState.Position.X >= InspectorX && MouseState.Position.Y >= InspectorTop;
    private sealed record InspectorRow(string Label, string Value, Action? Minus = null, Action? Plus = null, Action? Edit = null);
    private List<InspectorRow> InspectorRows()
    {
        if (_layerTab) return LayerRows();
        var rows = new List<InspectorRow>();
        void Toggle(string label, bool value, Action action) => rows.Add(new(label, value ? "ON" : "OFF", Edit: action));
        void Info(string label, string value) => rows.Add(new(label,value));
        void ActionRow(string label, Action action) => rows.Add(new(label,"열기",Edit:action));
        if (_tool == Tool.Tile || _tool == Tool.Block)
        {
            if (_tool == Tool.Tile) { var t = CurrentTile(); Info("타일", t == null ? "-" : $"{t.Id}: {t.Name}"); Info("기본 충돌", t == null ? "-" : t.Blocked ? "차단" : "통행"); }
            rows.Add(new("브러시 크기", _brush.ToString(), ()=>_brush=Math.Max(1,_brush-1), ()=>_brush=Math.Min(32,_brush+1)));
            string[] shapes = {"브러시","직선","사각형","채운 사각형","타원","채운 타원","채우기"};
            rows.Add(new("그리기",shapes[(int)_shape],()=>_shape=(Shape)(((int)_shape+6)%7),()=>_shape=(Shape)(((int)_shape+1)%7)));
            Toggle("원형 브러시",_roundBrush,()=>_roundBrush=!_roundBrush);
            if (_tool == Tool.Tile) rows.Add(new("지형 마스크",_terrainMask?.ToString() ?? "OFF",Edit:()=>{_terrainMask=null; Say("Terrain mask cleared");}));
        }
        else if (_tool == Tool.Spawn)
        {
            rows.Add(new("몬스터 ID",_monsterId.ToString(),()=>_monsterId=Math.Max(1u,_monsterId-(_monsterId>1?1u:0u)),()=>{if(_monsterId<uint.MaxValue)_monsterId++;},()=>InspectorNumber("몬스터 ID",1,uint.MaxValue,_monsterId,v=>_monsterId=(uint)v)));
            rows.Add(new("스폰 수량",_spawnCount.ToString(),()=>_spawnCount=Math.Max(1u,_spawnCount-1),()=>_spawnCount=Math.Min(999u,_spawnCount+1),()=>InspectorNumber("스폰 수량",1,999,_spawnCount,v=>_spawnCount=(uint)v)));
            rows.Add(new("스폰 반경",$"{_spawnRadius:0.0}",()=>_spawnRadius=Math.Max(1,_spawnRadius-1),()=>_spawnRadius=Math.Min(200,_spawnRadius+1),()=>InspectorNumber("스폰 반경",1,200,(decimal)_spawnRadius,v=>_spawnRadius=(float)v,1)));
        }
        else if (_tool == Tool.Forest)
        {
            rows.Add(new("배치 밀도",$"{_forestDensity:0.00}",()=>_forestDensity=Math.Max(.25f,_forestDensity/1.25f),()=>_forestDensity=Math.Min(12,_forestDensity*1.25f)));
            Info("다음 시드",_forestSeed.ToString());
            Toggle("전체 오브젝트 지우기",_eraseAllObjects,()=>{_eraseAllObjects=!_eraseAllObjects;});
        }
        else if (_tool == Tool.Object)
        {
            Info("템플릿",_templateNames.Count>0?_templateNames[_tplIdx]:"-");
            rows.Add(new("배치 회전",$"{_ghostRot:0}°",()=>_ghostRot=(_ghostRot+345)%360,()=>_ghostRot=(_ghostRot+15)%360));
            ActionRow("템플릿 검색",SearchTemplate);
        }
        else if (_tool == Tool.Select)
        {
            Info("선택 개수",_selection.Count.ToString());
            if (_selection.Count==1) { var o=_selection[0]; Info("템플릿",o.Template); Info("위치",$"{o.X:0.0}, {o.Y:0.0}"); Info("회전 / 크기",$"{o.Rotation:0}° / {o.Scale:0.00}"); }
            if (_selection.Count>0) { ActionRow("속성 / 그룹 편집",EditObjectProperties); ActionRow("선택 위치 이동",FocusSelection); }
        }
        Toggle("좌표 스냅",_snap,()=>_snap=!_snap);
        ActionRow("상세 설정",ShowWorkspace);
        return rows;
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
    private int InspectorCapacity => Math.Max(1,(InspectorHeight-42)/InspectorRowHeight);
    private int InspectorStart(int count) => Math.Clamp(_inspectorScroll,0,Math.Max(0,count-InspectorCapacity));
    private void ScrollInspector(float delta) { _inspectorScroll=Math.Clamp(InspectorStart(InspectorRows().Count)+(delta<0?1:-1),0,Math.Max(0,InspectorRows().Count-InspectorCapacity)); }
    private void ClickInspector()
    {
        if(Editing || _panning) return;
        var rows=InspectorRows(); int y=(int)MouseState.Position.Y-InspectorTop-36;
        if(y<0) { ToggleLayerTab(); return; } int i=y/InspectorRowHeight+InspectorStart(rows.Count); if(i>=rows.Count || y/InspectorRowHeight>=InspectorCapacity)return;
        var r=rows[i]; float x=MouseState.Position.X-InspectorX;
        try { if(x>=InspectorWidth-28 && r.Plus!=null)r.Plus(); else if(x>=InspectorWidth-56 && x<InspectorWidth-28 && r.Minus!=null)r.Minus(); else if(x<InspectorWidth-56 || (r.Minus==null && r.Plus==null))r.Edit?.Invoke(); } catch(Exception ex){Say(ex.Message);}
    }
    private void DrawInspector(Batch b)
    {
        if(!InspectorActive)return;
        var rows=InspectorRows(); int start=InspectorStart(rows.Count), height=InspectorHeight;
        string key=$"{InspectorWidth}|{height}|{_tool}|{_layerTab}|{start}|"+string.Join("|",rows.ConvertAll(r=>r.Label+":"+r.Value));
        if(_inspectorCache!=key || _inspectorTexture==0)
        {
            b.Flush();
            using var bmp=new Bitmap(InspectorWidth,height,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using(var g=Graphics.FromImage(bmp)) using(var font=new Font("Malgun Gothic",9)) using(var title=new Font("Malgun Gothic",11,FontStyle.Bold)) using(var fg=new SolidBrush(Color.FromArgb(235,239,245))) using(var bg=new SolidBrush(Color.FromArgb(47,55,68))) using(var fmt=new StringFormat{Trimming=StringTrimming.EllipsisCharacter,FormatFlags=StringFormatFlags.NoWrap})
            {
                g.Clear(Color.FromArgb(30,35,43)); g.DrawString(_layerTab ? "레이어  /  속성 전환" : "속성  /  레이어 전환",title,fg,8,8);
                for(int j=0;j<InspectorCapacity && start+j<rows.Count;j++) { var r=rows[start+j]; int y=36+j*InspectorRowHeight; g.FillRectangle(bg,4,y,InspectorWidth-8,28); g.DrawString(r.Label,font,fg,new RectangleF(8,y+5,104,23),fmt); g.DrawString(r.Value,font,fg,new RectangleF(114,y+5,r.Minus!=null?InspectorWidth-172:InspectorWidth-120,23),fmt); if(r.Minus!=null)g.DrawString("−",title,fg,InspectorWidth-53,y+2); if(r.Plus!=null)g.DrawString("+",title,fg,InspectorWidth-25,y+2); }
            }
            if(_inspectorTexture==0)_inspectorTexture=GL.GenTexture(); GL.BindTexture(TextureTarget.Texture2D,_inspectorTexture);
            var bits=bmp.LockBits(new Rectangle(0,0,bmp.Width,bmp.Height),ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try { GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.Rgba,bmp.Width,bmp.Height,0,OpenTK.Graphics.OpenGL4.PixelFormat.Bgra,PixelType.UnsignedByte,bits.Scan0); } finally { bmp.UnlockBits(bits); }
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Linear); GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Linear); _inspectorCache=key;
        }
        b.Texture(_inspectorTexture); b.Sprite(InspectorX,InspectorTop,InspectorWidth,height,0,0,1,1,Color4.White); b.Texture(0);
    }
    private void DisposeInspector(){if(_inspectorTexture!=0){GL.DeleteTexture(_inspectorTexture);_inspectorTexture=0;}_inspectorCache=null;}
}
