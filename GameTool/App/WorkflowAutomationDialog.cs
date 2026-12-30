using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Game.Tool;

internal sealed class WorkflowAutomationDialog : Form
{
    private readonly string root;
    private readonly string? data;
    private readonly ListView plan=new(){Dock=DockStyle.Fill,View=View.Details,CheckBoxes=true,FullRowSelect=true,MultiSelect=false,HideSelection=false};
    private readonly DataGridView results=Grid(),history=Grid();
    private readonly CheckBox stop=new(){Text="실패 시 후속 중단",AutoSize=true,Checked=true},repeat=new(){Text="반복 (분)",AutoSize=true};
    private readonly DateTimePicker date=new(){Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm:ss",Width=195};
    private readonly NumericUpDown interval=new(){Minimum=5,Maximum=1440,Value=60,Width=65};
    private readonly Button up=Btn("위로"),down=Btn("아래로"),save=Btn("구성 저장"),reset=Btn("기본 구성"),run=Btn("지금 실행"),arm=Btn("예약 활성화"),cancel=Btn("예약 해제 / 취소");
    private readonly Label status=new(){Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};
    private readonly System.Windows.Forms.Timer clock=new(){Interval=1000};
    private CancellationTokenSource? active;
    private WorkflowAutomationService.Recipe? armed;
    private DateTimeOffset? due;
    private int repeatMinutes;
    private bool closing;
    private static Button Btn(string title)=>new(){Text=title,AutoSize=true,Height=32};
    private static DataGridView Grid()=>new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,RowHeadersVisible=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=false};

    internal WorkflowAutomationDialog(string repositoryRoot,string? gameData)
    {
        root=System.IO.Path.GetFullPath(repositoryRoot);data=gameData;
        Text="작업 자동화 / 예약 — 읽기 전용";Size=new Size(1050,730);MinimumSize=new Size(850,620);AutoScaleMode=AutoScaleMode.Dpi;StartPosition=FormStartPosition.CenterParent;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=6};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,64));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,42));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,40));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,78));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,60));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,34));
        layout.Controls.Add(new Label{Dock=DockStyle.Fill,AutoEllipsis=true,Text=$"저장소: {root}\nGameData: {data??"(저장소 기본 경로)"}\n예약은 이 창과 GameTool이 열린 동안만 실행됩니다. 빌드·배포·파일 삭제·DB 변경은 수행하지 않습니다."},0,0);
        var config=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true};
        config.Controls.AddRange(new Control[]{up,down,save,reset,stop});layout.Controls.Add(config,0,1);
        plan.Columns.Add("실행 순서 / 작업",600);plan.Columns.Add("상태",165);layout.Controls.Add(plan,0,2);
        var scheduling=new FlowLayoutPanel{Dock=DockStyle.Fill,WrapContents=true,AutoScroll=true,Padding=new Padding(0,4,0,0)};
        date.Value=DateTime.Now.AddMinutes(5);
        scheduling.Controls.AddRange(new Control[]{run,date,repeat,interval,arm,cancel});layout.Controls.Add(scheduling,0,3);
        results.Columns.Add("step","작업");results.Columns.Add("state","상태");results.Columns.Add("summary","검사 결과");
        results.Columns[0].FillWeight=36;results.Columns[1].FillWeight=16;results.Columns[2].FillWeight=98;
        history.Columns.Add("time","시작 시각");history.Columns.Add("origin","유형");history.Columns.Add("state","종합");history.Columns.Add("summary","단계별 결과");
        history.Columns[0].FillWeight=35;history.Columns[1].FillWeight=15;history.Columns[2].FillWeight=15;history.Columns[3].FillWeight=100;
        var tabs=new TabControl{Dock=DockStyle.Fill};var resultPage=new TabPage("현재 실행 결과");resultPage.Controls.Add(results);var historyPage=new TabPage("최근 실행 이력 (50건)");historyPage.Controls.Add(history);tabs.TabPages.AddRange(new[]{resultPage,historyPage});
        layout.Controls.Add(tabs,0,4);layout.Controls.Add(status,0,5);Controls.Add(layout);ToolTheme.Apply(this);ToolTheme.MarkPrimary(run);
        status.Text="실행 준비 — 예약은 자동 복원되지 않습니다.";
        try{LoadPlan(WorkflowAutomationService.LoadRecipe(root));}catch(Exception ex){LoadPlan(WorkflowAutomationService.DefaultRecipe());status.Text="저장 구성 오류: "+ex.GetType().Name+" / 기본 구성 표시 (원본 유지)";}
        LoadHistory();
        up.Click+=(_,_)=>MovePlanItem(-1);down.Click+=(_,_)=>MovePlanItem(1);
        save.Click+=(_,_)=>{try{WorkflowAutomationService.SaveRecipe(root,Snapshot());status.Text="작업 구성 저장 완료 (예약 정보 제외)";}catch(Exception ex){status.Text="구성 저장 실패: "+ex.GetType().Name;}};
        reset.Click+=(_,_)=>LoadPlan(WorkflowAutomationService.DefaultRecipe());
        run.Click+=async(_,_)=>await StartAsync(Snapshot(),"수동");
        arm.Click+=(_,_)=>Arm();
        cancel.Click+=(_,_)=>{Disarm();active?.Cancel();status.Text=active!=null?"취소 요청 중…":"예약 해제";RefreshControls();};
        repeat.CheckedChanged+=(_,_)=>RefreshControls();
        clock.Tick+=async(_,_)=>await TickAsync();clock.Start();
        FormClosing+=(_,e)=>{Disarm();clock.Stop();if(active!=null){closing=true;e.Cancel=true;active.Cancel();status.Text="취소 후 닫는 중…";}};
        Disposed+=(_,_)=>{clock.Dispose();active?.Cancel();};
        RefreshControls();
    }
    private static string NameOf(string id)=>WorkflowAutomationService.Steps.FirstOrDefault(s=>s.Id==id)?.Name??id;
    private void LoadPlan(WorkflowAutomationService.Recipe recipe)
    {
        plan.Items.Clear();
        foreach(string id in recipe.Order){var item=new ListViewItem(NameOf(id)){Tag=id,Checked=recipe.Enabled.Contains(id)};item.SubItems.Add("대기");plan.Items.Add(item);}
        stop.Checked=recipe.StopOnFailure;
    }
    private WorkflowAutomationService.Recipe Snapshot()=>new(plan.Items.Cast<ListViewItem>().Select(i=>(string)i.Tag!).ToArray(),plan.CheckedItems.Cast<ListViewItem>().Select(i=>(string)i.Tag!).ToArray(),stop.Checked);
    private void MovePlanItem(int direction)
    {
        if(plan.SelectedIndices.Count==0)return;
        int source=plan.SelectedIndices[0],target=source+direction;if(target<0||target>=plan.Items.Count)return;
        var item=plan.Items[source];plan.Items.RemoveAt(source);plan.Items.Insert(target,item);item.Selected=true;item.EnsureVisible();
    }
    private void LoadHistory()
    {
        history.Rows.Clear();
        try
        {
            foreach(var h in WorkflowAutomationService.History(root).Take(50))
                history.Rows.Add(h.Started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),h.Origin,h.State,string.Join(" / ",h.Outcomes.Select(o=>NameOf(o.Id)+": "+o.State)));
        }
        catch(Exception ex){status.Text="이력 읽기 실패: "+ex.GetType().Name;}
    }
    private void Arm()
    {
        if(closing||IsDisposed||Disposing||active!=null||armed!=null)return;
        var recipe=Snapshot();
        if(recipe.Enabled.Length==0){status.Text="작업을 하나 이상 선택하세요.";return;}
        DateTime local=DateTime.SpecifyKind(date.Value,DateTimeKind.Unspecified);
        if(TimeZoneInfo.Local.IsInvalidTime(local)||TimeZoneInfo.Local.IsAmbiguousTime(local)){status.Text="불명확한 로컬 시각입니다. 다른 시각을 지정하세요.";return;}
        var next=new DateTimeOffset(local,TimeZoneInfo.Local.GetUtcOffset(local));
        if(next<=DateTimeOffset.Now){status.Text="미래 시각을 지정하세요.";return;}
        if(MessageBox.Show(this,"이 창이 열린 동안 선택된 읽기 전용 검사를 예약합니다.\n종료 후 재개되지 않습니다. 활성화하시겠습니까?","예약 확인",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        if(next<=DateTimeOffset.Now){status.Text="확인 중 예약 시각이 지났습니다. 다시 지정하세요.";return;}
        armed=recipe;due=next;repeatMinutes=repeat.Checked?(int)interval.Value:0;ShowDue();RefreshControls();
    }
    private void Disarm(){armed=null;due=null;repeatMinutes=0;}
    private void ShowDue(){if(due is DateTimeOffset next)status.Text="다음 실행: "+next.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")+(repeatMinutes>0?$" / 완료 후 {repeatMinutes}분마다":" / 1회");}
    private async Task TickAsync()
    {
        if(closing||IsDisposed||Disposing||active!=null||armed==null||due==null||DateTimeOffset.Now<due.Value)return;
        if(DateTimeOffset.Now-due.Value>TimeSpan.FromMinutes(5))
        {
            if(repeatMinutes>0){due=DateTimeOffset.Now.AddMinutes(repeatMinutes);status.Text="누락된 예약 건너뜀 / 다음: "+due.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");}
            else{Disarm();status.Text="지연된 1회 예약 건너뜀";}
            RefreshControls();return;
        }
        var recipe=armed;due=null;
        if(repeatMinutes==0)Disarm();
        await StartAsync(recipe,"예약");
        if(!IsDisposed&&armed!=null&&repeatMinutes>0&&!closing){due=DateTimeOffset.Now.AddMinutes(repeatMinutes);status.Text+=" | 다음: "+due.Value.ToLocalTime().ToString("HH:mm:ss");}
        if (!IsDisposed) RefreshControls();
    }
    private void RefreshControls()
    {
        bool editable=active==null&&armed==null;
        foreach(Control c in new Control[]{plan,up,down,save,reset,stop,run,arm,date,repeat})c.Enabled=editable;
        interval.Enabled=editable&&repeat.Checked;cancel.Enabled=active!=null||armed!=null;
    }
    private async Task StartAsync(WorkflowAutomationService.Recipe recipe,string origin)
    {
        if(closing||IsDisposed||Disposing||active!=null)return;
        if(recipe.Enabled.Length==0){status.Text="작업을 하나 이상 선택하세요.";return;}
        active=new();RefreshControls();results.Rows.Clear();
        foreach(ListViewItem item in plan.Items)item.SubItems[1].Text=recipe.Enabled.Contains((string)item.Tag!)?"대기":"제외";
        status.Text=origin+" 실행 중…";
        try
        {
            var record=await WorkflowAutomationService.ExecuteAsync(root,data,recipe,origin,outcome=>
            {
                if(IsDisposed || Disposing)return;
                foreach(ListViewItem item in plan.Items)if((string)item.Tag! == outcome.Id)item.SubItems[1].Text=outcome.State;
                if(outcome.State=="실행 중"){status.Text=NameOf(outcome.Id)+" 검사 중…";return;}
                int index=results.Rows.Add(NameOf(outcome.Id),outcome.State,outcome.Summary);
                results.Rows[index].Cells[1].Style.ForeColor=outcome.State=="실패"?Color.Firebrick:outcome.State=="주의"?Color.DarkGoldenrod:outcome.State=="통과"?Color.DarkGreen:Color.DimGray;
            },active.Token);
            if(IsDisposed||Disposing)return;
            status.Text=$"{origin} 완료: {record.State} / {record.Outcomes.Length}단계";
            try{WorkflowAutomationService.Remember(root,record);LoadHistory();}catch(Exception ex){status.Text+=" | 이력 저장 실패: "+ex.GetType().Name;}
        }
        catch(Exception ex){if(!IsDisposed&&!Disposing)status.Text="실행 실패: "+ex.GetType().Name;}
        finally{active.Dispose();active=null;if(!IsDisposed&&!Disposing){RefreshControls();if(closing)Close();}}
    }
}
