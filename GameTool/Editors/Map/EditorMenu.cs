using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Game.MapEditor;

public sealed partial class EditorWindow
{
    private NativeEditorMenu? _editorMenu;
    private void InstallEditorMenu()
    {
        try
        {
            _editorMenu = new NativeEditorMenu(this);
        }
        catch (Exception ex) { Say("Menu unavailable; Tab workspace remains available: " + ex.Message); }
    }
    private sealed class NativeEditorMenu : IDisposable
    {
        private readonly EditorWindow _owner;
        private readonly Dictionary<uint, (Action Run, Func<bool>? Checked)> _commands = new();
        private readonly Queue<uint> _pending = new();
        private readonly SubclassProc _proc;
        private IntPtr _hwnd, _menu;
        private bool _hooked, _attached;
        private uint _next = 20000;
        private const uint Popup = 0x10, Separator = 0x800;
        public NativeEditorMenu(EditorWindow owner)
        {
            _owner = owner; _proc = WindowProc;
            string oldTitle = owner.Title, token = "MapEditor-" + Guid.NewGuid().ToString("N");
            try
            {
                owner.Title = token;
                _hwnd = FindWindowW(null, token);
            }
            finally { owner.Title = oldTitle; }
            if (_hwnd == IntPtr.Zero || GetWindowThreadProcessId(_hwnd, out _) != GetCurrentThreadId()) throw new InvalidOperationException("GLFW window handle not found on editor thread");
            try
            {
                _menu = CreateMenu(); if (_menu == IntPtr.Zero) throw new InvalidOperationException("CreateMenu failed");
                var file = Group("파일(&F)");
                Item(file,"맵 저장\tCtrl+S",owner.Save); Item(file,"복구 스냅샷\tCtrl+Shift+S",()=>owner.BackupRecovery(true));
                Sep(file); Item(file,"맵 통합 검증...",owner.AuditMap); Item(file,"Excel 내보내기\tCtrl+E",owner.ExportXlsx); Item(file,"JSON 내보내기\tCtrl+Shift+E",owner.ExportJson); Sep(file); Item(file,"닫기",owner.Close);
                var edit = Group("편집(&E)");
                Item(edit,"실행 취소\tCtrl+Z",()=>History(false)); Item(edit,"다시 실행\tCtrl+Y",()=>History(true)); Sep(edit);
                Item(edit,"전체 오브젝트 선택\tCtrl+A",()=>{owner._selection.Clear();owner._selection.AddRange(owner._map.Objects);owner._tool=Tool.Select;});
                Item(edit,"선택 해제",()=>{owner._selection.Clear();owner._selectedChunk=null;}); Item(edit,"복제\tCtrl+D",owner.Duplicate); Item(edit,"삭제\tDelete",owner.DeleteSelection);
                var region = Group("영역 편집");
                Item(region,"영역 선택 (두 셀 클릭)",owner.BeginRegionSelect,()=>owner._regionMode==RegionMode.Select);
                Item(region,"영역 복사\tCtrl+C",owner.CopyRegion); Item(region,"영역 붙여넣기\tCtrl+V",owner.BeginRegionPaste);
                Item(region,"영역 선택 해제",owner.ClearRegion); Sep(region);
                Item(region,"시계 방향 90도 회전",()=>owner.TransformRegion(RegionTransform.Clockwise));
                Item(region,"180도 회전",()=>owner.TransformRegion(RegionTransform.HalfTurn));
                Item(region,"반시계 방향 90도 회전",()=>owner.TransformRegion(RegionTransform.CounterClockwise));
                Item(region,"좌우 반전",()=>owner.TransformRegion(RegionTransform.FlipHorizontal));
                Item(region,"상하 반전",()=>owner.TransformRegion(RegionTransform.FlipVertical)); Sep(region);
                Item(region,"지형 프리팹 저장...",owner.SaveTerrainPrefab);
                Item(region,"지형 프리팹 불러오기...",owner.LoadTerrainPrefab); Sep(region);
                Item(region,"지형 붙여넣기",()=>owner._regionTiles=!owner._regionTiles,()=>owner._regionTiles);
                Item(region,"충돌 붙여넣기",()=>owner._regionBlocks=!owner._regionBlocks,()=>owner._regionBlocks);
                Sep(region);
                Item(region,"지형 경계 보정 (4방향)...",()=>owner.SmoothTerrainRegion(false));
                Item(region,"지형 경계 보정 (8방향)...",()=>owner.SmoothTerrainRegion(true));
                var tools = Group("도구(&T)");
                string[] names={"타일","충돌","오브젝트","몬스터 스폰","선택","숲 배치"};
                for(int i=0;i<names.Length;i++){Tool t=(Tool)i;Item(tools,$"{names[i]}\t{i+1}",()=>{owner._tool=t;owner._palettePage=0;},()=>owner._tool==t);}
                Sep(tools); Item(tools,"편집 작업실\tTab",owner.ShowWorkspace); Item(tools,"아틀라스\tF2",owner.ToggleAtlasPanel,()=>owner._atlasPanel); Item(tools,"템플릿 검색\tCtrl+F",owner.SearchTemplate);
                var shape=Group("브러시(&B)"); string[] shapes={"브러시","선","사각형","채운 사각형","타원","채운 타원","영역 채우기"};
                for(int i=0;i<shapes.Length;i++){Shape s=(Shape)i;Item(shape,shapes[i],()=>owner._shape=s,()=>owner._shape==s);}
                Sep(shape); Item(shape,"크기 증가",()=>owner._brush=Math.Min(32,owner._brush+1)); Item(shape,"크기 감소",()=>owner._brush=Math.Max(1,owner._brush-1)); Item(shape,"원형 브러시\tF7",()=>owner._roundBrush=!owner._roundBrush,()=>owner._roundBrush);
                Sep(shape); Item(shape,"단일 타일",()=>owner.SetVariationMode(VariationMode.Single),()=>owner._variationMode==VariationMode.Single);
                Item(shape,"가중치 랜덤 브러시",()=>owner.SetVariationMode(VariationMode.Weighted),()=>owner._variationMode==VariationMode.Weighted);
                Item(shape,"반복 패턴 브러시",()=>owner.SetVariationMode(VariationMode.Pattern),()=>owner._variationMode==VariationMode.Pattern);
                Item(shape,"멀티 타일 브러시 설정...",owner.ConfigureVariation);
                Item(shape,"브러시 프리셋 저장...",owner.SaveVariation);
                Item(shape,"브러시 프리셋 불러오기...",owner.LoadVariation);
                var obj=Group("오브젝트(&O)"); Item(obj,"속성\tF6",owner.EditObjectProperties); Item(obj,"그룹 편집\tCtrl+G",owner.EditGroup); Item(obj,"15도 회전",()=>owner.Rotate(15)); Item(obj,"-15도 회전",()=>owner.Rotate(-15)); Item(obj,"크기 확대",()=>owner.ScaleSelection(1.1f)); Item(obj,"크기 축소",()=>owner.ScaleSelection(1f/1.1f));
                Sep(obj);
                Item(obj,"수평 정렬 (Y 중심)",()=>owner.ArrangeObjects(GroupAction.AlignY));
                Item(obj,"수직 정렬 (X 중심)",()=>owner.ArrangeObjects(GroupAction.AlignX));
                Item(obj,"수평 균등 간격",()=>owner.ArrangeObjects(GroupAction.DistributeX));
                Item(obj,"수직 균등 간격",()=>owner.ArrangeObjects(GroupAction.DistributeY));
                Item(obj,"그룹 중심 시계 방향 90도",()=>owner.ArrangeObjects(GroupAction.RotateCW));
                Item(obj,"그룹 중심 반시계 방향 90도",()=>owner.ArrangeObjects(GroupAction.RotateCCW));
                Item(obj,"선택 좌표 격자 스냅",()=>owner.ArrangeObjects(GroupAction.Snap));
                Item(obj,"그룹 중심 확대",()=>owner.ArrangeObjects(GroupAction.ScaleUp));
                Item(obj,"그룹 중심 축소",()=>owner.ArrangeObjects(GroupAction.ScaleDown));
                Sep(obj); Item(obj,"고급 랜덤 배치...",owner.RandomizeObjects); Item(obj,"숲 브러시 시드 설정...",owner.ConfigureForestSeed); Item(obj,"숲 자동 배치 설정...",owner.ConfigureForestPlacement);
                var spawn=Group("스폰(&P)");
                Item(spawn,"Zone 스폰 검증...",owner.AuditSpawns);
                Item(spawn,"검증 경고 표시",()=>owner._spawnAuditOverlay=!owner._spawnAuditOverlay,()=>owner._spawnAuditOverlay);
                Item(spawn,"검증 표시 초기화",()=>owner._spawnWarnings.Clear());
                Item(spawn,"충돌 중심 배치 금지",()=>owner._protectSpawnCenter=!owner._protectSpawnCenter,()=>owner._protectSpawnCenter);
                var view=Group("보기(&V)"); Item(view,"레이아웃 저장",owner.SaveEditorLayout); Item(view,"레이아웃 초기화",owner.ResetEditorLayout); Item(view,"집중 편집 모드",owner.ToggleLayoutFocus,()=>owner._layoutFocus); Item(view,"하단 상태바",()=>owner._statusVisible=!owner._statusVisible,()=>owner._statusVisible); Item(view,"레이어 관리",()=>{if(!owner._layerTab)owner.ToggleLayerTab(); else owner._inspectorVisible=true;},()=>owner._layerTab && owner._inspectorVisible); Item(view,"기본 지형",()=>owner._showTerrain=!owner._showTerrain,()=>owner._showTerrain); Item(view,"미니맵",()=>owner._miniVisible=!owner._miniVisible,()=>owner._miniVisible); Item(view,"미니맵 스폰",()=>owner._miniSpawns=!owner._miniSpawns,()=>owner._miniSpawns); Item(view,"미니맵 청크",()=>owner._miniChunks=!owner._miniChunks,()=>owner._miniChunks); Item(view,"우측 속성 패널",()=>owner._inspectorVisible=!owner._inspectorVisible,()=>owner._inspectorVisible); Item(view,"좌측 타일 팔레트",()=>owner._leftPalette=!owner._leftPalette,()=>owner._leftPalette); Item(view,"타일 팔레트 설정",owner.ShowTileFilter); Item(view,"상단 툴바",()=>owner._toolbarVisible=!owner._toolbarVisible,()=>owner._toolbarVisible); Item(view,"전체 맵\tHome",owner.Fit); Item(view,"선택 위치\tF11",owner.FocusSelection); Sep(view);
                Item(view,"격자\tG",()=>owner._showGrid=!owner._showGrid,()=>owner._showGrid); Item(view,"충돌\tB",()=>owner._showCollision=!owner._showCollision,()=>owner._showCollision); Item(view,"오브젝트\tO",()=>owner._showObjects=!owner._showObjects,()=>owner._showObjects); Item(view,"스폰\tF9",()=>owner._showSpawns=!owner._showSpawns,()=>owner._showSpawns); Item(view,"청크 격자\tF10",()=>owner._showChunkGrid=!owner._showChunkGrid,()=>owner._showChunkGrid); Item(view,"고해상도 경관\tF3",()=>owner._showLandscape=!owner._showLandscape,()=>owner._showLandscape); Item(view,"그림자\tF4",()=>owner._showShadows=!owner._showShadows,()=>owner._showShadows); Item(view,"좌표 스냅\tN",()=>owner._snap=!owner._snap,()=>owner._snap); Item(view,"조명 변경\tF5",()=>owner._lightMode=(owner._lightMode+1)%LightNames.Length); Item(view,"경관 레이어\tCtrl+L",()=>owner._landscape?.ChooseVisibility());
                var help=Group("도움말(&H)"); Item(help,"단축키\tF1",()=>System.Windows.Forms.MessageBox.Show(Help,"Map editor shortcuts"));
                if (!SetWindowSubclass(_hwnd,_proc,(UIntPtr)1,UIntPtr.Zero)) throw new InvalidOperationException("SetWindowSubclass failed"); _hooked=true;
                if (!SetMenu(_hwnd,_menu)) throw new InvalidOperationException("SetMenu failed"); _attached=true; DrawMenuBar(_hwnd);
            }
            catch { Dispose(); throw; }
        }
        private void History(bool redo)
        {
            if (!_owner.AllowHistory() || !(redo?_owner._history.Redo():_owner._history.Undo())) return;
            _owner._dirtyFile=_owner._history.IsDirty; _owner._sortedStale=true; _owner._selection.RemoveAll(o=>!_owner._map.Objects.Contains(o));
        }
        private IntPtr Group(string name)
        {
            IntPtr p=CreatePopupMenu(); if(p==IntPtr.Zero) throw new InvalidOperationException("CreatePopupMenu failed");
            if(!AppendMenuW(_menu,Popup,(UIntPtr)(ulong)p.ToInt64(),name)){DestroyMenu(p);throw new InvalidOperationException("AppendMenu failed");} return p;
        }
        private void Item(IntPtr p,string name,Action run,Func<bool>? check=null)
        { uint id=_next++; if(!AppendMenuW(p,0,(UIntPtr)id,name))throw new InvalidOperationException("AppendMenu failed"); _commands.Add(id,(run,check)); }
        private static void Sep(IntPtr p){if(!AppendMenuW(p,Separator,UIntPtr.Zero,null))throw new InvalidOperationException("AppendMenu failed");}
        private IntPtr WindowProc(IntPtr h,uint msg,UIntPtr w,IntPtr l,UIntPtr id,UIntPtr data)
        {
            if(msg==0x111 && l==IntPtr.Zero && _commands.ContainsKey((uint)(w.ToUInt64()&0xffff))) { _pending.Enqueue((uint)(w.ToUInt64()&0xffff)); return IntPtr.Zero; }
            if(msg==0x117) foreach(var c in _commands) if(c.Value.Checked!=null) CheckMenuItem(_menu,c.Key,c.Value.Checked()?8u:0u);
            return DefSubclassProc(h,msg,w,l);
        }
        public bool Dispatch()
        {
            if(_pending.Count==0)return false;
            uint id=_pending.Dequeue();
            if(_owner.Editing || _owner._panning || _owner._miniDrag || _owner._layoutDrag != 0){_owner.Say("Finish current edit before using menu");return true;}
            try{_commands[id].Run();}catch(Exception ex){_owner.Say(ex.Message);System.Windows.Forms.MessageBox.Show(ex.Message,"Map editor");} return true;
        }
        public void Dispose()
        {
            if(_hooked){RemoveWindowSubclass(_hwnd,_proc,(UIntPtr)1);_hooked=false;}
            if(_attached){SetMenu(_hwnd,IntPtr.Zero);_attached=false;}
            if(_menu!=IntPtr.Zero){DestroyMenu(_menu);_menu=IntPtr.Zero;}
        }
        private delegate IntPtr SubclassProc(IntPtr h,uint msg,UIntPtr w,IntPtr l,UIntPtr id,UIntPtr data);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls,string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h,out uint process);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern IntPtr CreateMenu();
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr h,uint flags,UIntPtr id,string? text);
        [DllImport("user32.dll")] private static extern bool SetMenu(IntPtr h,IntPtr menu);
        [DllImport("user32.dll")] private static extern bool DrawMenuBar(IntPtr h);
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr h);
        [DllImport("user32.dll")] private static extern uint CheckMenuItem(IntPtr h,uint id,uint flags);
        [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr h,SubclassProc proc,UIntPtr id,UIntPtr data);
        [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr h,SubclassProc proc,UIntPtr id);
        [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h,uint msg,UIntPtr w,IntPtr l);
    }
}
