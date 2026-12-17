using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Collections.Generic;
using OpenTK.Mathematics;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private int _layoutLeft=240, _layoutRight=260, _layoutMini=230, _layoutDrag;
    private bool _layoutFocus;
    private bool[]? _layoutBeforeFocus;
    private string LayoutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameTool", "MapEditor", "Zone"+_map.ZoneId, "EditorSettings.json");
    public sealed class LayoutSettings
    {
        public int Version {get;set;}=1;
        public int Left {get;set;}=240;
        public int Right {get;set;}=260;
        public int Mini {get;set;}=230;
        public int Thumb {get;set;}=48;
        public bool[]? Panels {get;set;}
        public bool[]? Layers {get;set;}
        public int[]? Favorites {get;set;}
        public int[]? Recent {get;set;}
        public Dictionary<int,float[]>? Bookmarks {get;set;}
    }
    private bool[] LayoutPanels()=>new[]{_leftPalette,_inspectorVisible,_miniVisible,_toolbarVisible,_statusVisible,_layerTab};
    private void ApplyLayoutPanels(bool[] p) { if(p.Length!=6)return; _leftPalette=p[0];_inspectorVisible=p[1];_miniVisible=p[2];_toolbarVisible=p[3];_statusVisible=p[4];_layerTab=p[5]; }
    private void ToggleLayoutFocus()
    {
        if(!_layoutFocus){_layoutBeforeFocus=LayoutPanels();_leftPalette=_inspectorVisible=_miniVisible=_toolbarVisible=_statusVisible=false;}
        else if(_layoutBeforeFocus!=null) ApplyLayoutPanels(_layoutBeforeFocus);
        _layoutFocus=!_layoutFocus;
    }
    private void ResetEditorLayout()
    {
        if(_layoutFocus)ToggleLayoutFocus();
        _layoutLeft=240;_layoutRight=260;_layoutMini=230;_tileThumb=48;
        ApplyLayoutPanels(new[]{true,true,true,true,true,false});
        SaveEditorLayout();
    }
    private void LoadEditorLayout()
    {
        try {
            if(!File.Exists(LayoutPath))return;
            var s=JsonSerializer.Deserialize<LayoutSettings>(File.ReadAllText(LayoutPath)); if(s==null||s.Version!=1)return;
            _layoutLeft=Math.Clamp(s.Left,150,480);_layoutRight=Math.Clamp(s.Right,260,520);_layoutMini=Math.Clamp(s.Mini,140,420);_tileThumb=Math.Clamp(s.Thumb,30,90);
            if(s.Panels!=null)ApplyLayoutPanels(s.Panels);
            if(s.Layers is {Length:12} l){_showTerrain=l[0];_showCollision=l[1];_showObjects=l[2];_showSpawns=l[3];_showLandscape=l[4];_showShadows=l[5];_showGrid=l[6];_showChunkGrid=l[7];_lockTile=l[8];_lockBlock=l[9];_lockObject=l[10];_lockSpawn=l[11];}
            var ids=new HashSet<int>(_map.TileDefs.Select(t=>(int)t.Id));
            if(s.Favorites!=null)_favoriteTiles.UnionWith(s.Favorites.Where(ids.Contains));
            if(s.Recent!=null)_recentTiles.AddRange(s.Recent.Where(ids.Contains).Distinct().Take(40));
            if(s.Bookmarks!=null)foreach(var p in s.Bookmarks)if(p.Key>=1&&p.Key<=9&&p.Value is {Length:3} v&&v.All(float.IsFinite)&&v[2]>0)_viewBookmarks[p.Key]=(v[0],v[1],v[2]);
        } catch(Exception ex){Console.WriteLine("Editor settings load: "+ex.Message);}
    }
    private void SaveEditorLayout()
    {
        try {
            var s=new LayoutSettings{Left=_layoutLeft,Right=_layoutRight,Mini=_layoutMini,Thumb=_tileThumb,Panels=_layoutFocus?_layoutBeforeFocus:LayoutPanels(),Layers=new[]{_showTerrain,_showCollision,_showObjects,_showSpawns,_showLandscape,_showShadows,_showGrid,_showChunkGrid,_lockTile,_lockBlock,_lockObject,_lockSpawn},Favorites=_favoriteTiles.ToArray(),Recent=_recentTiles.ToArray(),Bookmarks=_viewBookmarks.ToDictionary(p=>p.Key,p=>new[]{p.Value.X,p.Value.Y,p.Value.Zoom})};
            string path=LayoutPath;Directory.CreateDirectory(Path.GetDirectoryName(path)!);string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{File.WriteAllText(temp,JsonSerializer.Serialize(s,new JsonSerializerOptions{WriteIndented=true}));File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}
        }catch(Exception ex){Console.WriteLine("Editor settings save: "+ex.Message);}
    }
    private int LayoutGrip()
    {
        if(_atlasPanel)return 0;
        var p=MouseState.Position;
        if(p.Y>=ContentBottom)return 0;
        if(LeftPaletteActive&&p.Y>=PaletteTop&&Math.Abs(p.X-LeftPaletteWidth)<=4)return 1;
        if(InspectorActive&&p.Y>=InspectorTop&&Math.Abs(p.X-InspectorX)<=4)return 2;
        if(MiniActive&&p.X>=InspectorX&&Math.Abs(p.Y-MiniTop)<=4)return 3;
        return 0;
    }
    private void ResizeLayout()
    {
        var p=MouseState.Position;
        if(_layoutDrag==1)_layoutLeft=Math.Clamp((int)p.X,150,480);
        if(_layoutDrag==2)_layoutRight=Math.Clamp(_cam.Width-(int)p.X,260,520);
        if(_layoutDrag==3)_layoutMini=Math.Clamp(ContentBottom-(int)p.Y,140,420);
    }
    private void DrawLayoutGrips(Batch b)
    {
        if(_atlasPanel)return;
        int hit=_layoutDrag!=0?_layoutDrag:LayoutGrip();
        Color4 C(int i)=>hit==i?new Color4(.3f,.65f,1f,1f):new Color4(.35f,.4f,.47f,1f);
        b.Texture(0);
        if(LeftPaletteActive)b.Rect(LeftPaletteWidth-2,PaletteTop,4,ContentBottom-PaletteTop,C(1));
        if(InspectorActive)b.Rect(InspectorX-2,InspectorTop,4,ContentBottom-InspectorTop,C(2));
        if(MiniActive)b.Rect(InspectorX,MiniTop-2,InspectorWidth,4,C(3));
    }
}
