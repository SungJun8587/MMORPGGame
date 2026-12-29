using System;
using System.Linq;
using Core.Ui;
using GameViewer.Core.Config;

namespace GameViewer.Core.Ui
{
    public sealed class WindowManagementWindow : UiWindow
    {
        public const string WindowId = "window-management";
        private const int PageSize = 7;
        private readonly UiPanel _rows;
        private readonly UiLabel _status;
        private int _page;
        private string _signature;
        public WindowManagementWindow() : base(WindowId, "창 관리", 680, 550)
        {
            Add(new UiLabel("열린 창의 최상위 표시와 위치를 관리합니다.", new UiRect(20,44,640,26),new UiTextStyle(15,UiTheme.Text)));
            Add(new UiLabel("앞 → 뒤     |     창 이름                         최상위",new UiRect(24,78,630,24),new UiTextStyle(13,UiTheme.TextDim)));
            _rows=Add(new UiPanel(new UiRect(20,108,640,280)){Fill=UiTheme.Surface,Border=UiTheme.BorderMutedGold,Radius=5});
            Add(new UiButton("이전",new UiRect(20,394,70,28),()=>{_page=Math.Max(0,_page-1);Refresh();}));
            Add(new UiButton("다음",new UiRect(96,394,70,28),()=>{_page++;Refresh();}));
            Add(new UiButton("기본 배치",new UiRect(340,394,120,28),()=>{Manager.ResetLayout();Refresh();_status.Text="기본 배치 적용 · 저장 필요";}));
            Add(new UiButton("배치 저장",new UiRect(468,394,192,28),Save){Style=UiButtonStyle.Primary});
            var hud=EngineConfig.Pending.HudLayout ??= new HudLayoutSettings();
            Add(new UiSlider("메뉴 가로 위치",new UiRect(20,465,310,30),0,100,Math.Clamp(hud.MenuX,0,100),v=>hud.MenuX=v){Step=1,Format=v=>v+"%"});
            Add(new UiSlider("메뉴 세로 위치",new UiRect(350,465,310,30),0,100,Math.Clamp(hud.MenuY,0,100),v=>hud.MenuY=v){Step=1,Format=v=>v+"%"});
            _status=Add(new UiLabel("변경 즉시 적용 · 저장하면 재실행 후 복원",new UiRect(20,430,640,25),new UiTextStyle(13,UiTheme.TextDim)));
        }
        private UiWindow[] Listed()=>Manager.Windows.Where(w=>!w.Modal && w!=this).Reverse().ToArray();
        private string Signature()=>string.Join("|",Listed().Select(w=>w.Id+":"+Manager.IsPinned(w.Id)+":"+Manager.IsLocked(w.Id)));
        public override void OnOpen(){Refresh();}
        public override void OnUpdate(UiContext ctx){if(Manager!=null && _signature!=Signature())Refresh();}
        private void Refresh()
        {
            if(Manager==null)return;
            var list=Listed(); _page=Math.Clamp(_page,0,Math.Max(0,(list.Length-1)/PageSize));
            _rows.Clear(); _signature=Signature();
            if(list.Length==0)_rows.Add(new UiLabel("관리할 창을 먼저 열어 주세요.",new UiRect(12,12,610,30),new UiTextStyle(15,UiTheme.TextDim)));
            foreach(var w in list.Skip(_page*PageSize).Take(PageSize).Select((window,index)=>(window,index)))
            {
                string id=w.window.Id; int y=w.index*39+3;
                _rows.Add(new UiPanel(new UiRect(4,y,632,36)){Fill=UiTheme.SurfaceRaised,Radius=4});
                _rows.Add(new UiLabel(($"{_page*PageSize+w.index+1:00}  "+w.window.Title),new UiRect(12,y,250,36),new UiTextStyle(14,UiTheme.Text)));
                _rows.Add(new UiCheckbox("고정",new UiRect(270,y,100,36),Manager.IsPinned(id),v=>Manager.SetPinned(id,v)));
            }
        }
        private void Save()
        {
            var layout=new WindowLayoutSettings();
            foreach(string id in Manager.LayoutIds())
            {
                var e=new WindowLayoutEntry{Pinned=Manager.IsPinned(id),Locked=false,Order=null};
                var w=Manager.Find(id);
                if(w!=null && !w.Modal){e.X=w.Bounds.X;e.Y=w.Bounds.Y;}
                else if(Manager.WindowPositions.TryGetValue(id,out var pos)){e.X=pos.X;e.Y=pos.Y;}
                layout.Windows[id]=e;
            }
            var old=EngineConfig.Pending.WindowLayout; EngineConfig.Pending.WindowLayout=layout;
            if(EngineConfig.TrySavePersonalLayout(out string error))_status.Text="사용자 배치 저장 완료 · 다음 실행부터 복원";
            else {EngineConfig.Pending.WindowLayout=old;_status.Text="저장 실패: "+error;}
        }
        public static void Restore(UiManager manager)
        {
            var entries=EngineConfig.Current.WindowLayout?.Windows;
            if(entries==null)return;
            manager.RestoreLayoutOrder(entries.Where(p=>p.Value?.Order!=null).OrderBy(p=>p.Value.Order).Select(p=>p.Key));
            foreach(var pair in entries)
            {
                var e=pair.Value; if(e==null || string.IsNullOrWhiteSpace(pair.Key))continue;
                manager.SetPinned(pair.Key,e.Pinned);manager.SetLocked(pair.Key,e.Locked);
                if(e.X.HasValue && e.Y.HasValue && float.IsFinite(e.X.Value) && float.IsFinite(e.Y.Value))manager.WindowPositions[pair.Key]=new UiPoint(e.X.Value,e.Y.Value);
            }
        }
    }
}
