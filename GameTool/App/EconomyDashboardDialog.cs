using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static Game.Tool.EconomyDashboardService;
using Target=Game.Tool.EventLogBrowserService.Target;

namespace Game.Tool;

internal sealed class EconomyDashboardDialog : Form
{
    private sealed record Choice(Asset Asset) {public override string ToString()=>EconomyDashboardService.Label(Asset);}
    private readonly string root;
    private readonly ComboBox group=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=235};
    private readonly ComboBox asset=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=125};
    private readonly ComboBox bucket=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=95};
    private readonly TextBox item=new(){Width=85,MaxLength=10},account=new(){Width=100,MaxLength=19},
        character=new(){Width=100,MaxLength=19},channel=new(){Width=60,MaxLength=10};
    private readonly DateTimePicker from=new(){Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm",Width=158},
        to=new(){Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm",Width=158};
    private readonly NumericUpDown threshold=new(){Minimum=0,Maximum=long.MaxValue,ThousandsSeparator=true,Width=120};
    private readonly CheckBox linked=new(){Text="v5 콘텐츠 증거 집계",AutoSize=true,Checked=true};
    private readonly Button read=new(){Text="통계 조회",AutoSize=true},stop=new(){Text="취소",AutoSize=true,Enabled=false},reload=new(){Text="그룹 갱신",AutoSize=true};
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly TableLayoutPanel filters=new(){Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Margin=new Padding(0)};
    private readonly TabControl tabs=new(){Dock=DockStyle.Fill};
    private readonly Dictionary<Report,DataGridView> grids=new();
    private readonly Dictionary<Report,Label> notes=new();
    private readonly MovementChart chart=new(){Dock=DockStyle.Top,Height=205};
    private CancellationTokenSource? running;
    private Request? currentRequest;
    private readonly Button trace=new(){Text="선택 거래 상세 조회",AutoSize=true,Enabled=false};
    private bool closing,updating;
    private readonly static (Report Id,string Caption,string Help)[] Pages={
        (Report.Overview,"재화 현황","v2 확정 기록 · 생성/소멸·이체·정합 변동 분리 · 실제 전체 보유액 아님"),
        (Report.Trend,"기간별 추세","선택 재화/아이템 ID · 증가/감소 · UTC 구간 · 미수집 데이터는 반영되지 않음"),
        (Report.Reasons,"확정 사유별","v2 Reason 및 FlowType 기준 · SnapshotReconciliation은 정합 사유"),
        (Report.Linked,"콘텐츠별 사유","별도의 v5 일치 증거 · v2 총액과 합산 금지 · 순변동 0인 행동도 포함"),
        (Report.Characters,"계정·캐릭터","선택 자산의 증가량 상위 100항목 · 거래 ID 수는 행별 집계"),
        (Report.Review,"검토 후보","거래·계정·캐릭터 내 복수 증가, 산술 불일치, 기준량 이상 · 부정행위 확정 아님")
    };
    internal EconomyDashboardDialog(string repositoryRoot)
    {
        root=repositoryRoot;Text="게임 경제 통계 대시보드";StartPosition=FormStartPosition.CenterParent;
        Size=new Size(1350,810);MinimumSize=new Size(950,620);
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,125));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
        for(int i=0;i<3;i++)filters.RowStyles.Add(new RowStyle(SizeType.Percent,100f/3));
        var r1=MakeRow();Pair(r1,"그룹 LogDB",group);r1.Controls.Add(reload);Pair(r1,"상세 자산",asset);Pair(r1,"아이템 ID",item);Pair(r1,"구간",bucket);
        var r2=MakeRow();Pair(r2,"UTC 시작",from);Pair(r2,"UTC 종료(미포함)",to);Pair(r2,"계정",account);Pair(r2,"캐릭터",character);Pair(r2,"채널",channel);
        var r3=MakeRow();Pair(r3,"거래 증가 검토 기준(0=끔)",threshold);r3.Controls.Add(linked);
        filters.Controls.Add(r1,0,0);filters.Controls.Add(r2,0,1);filters.Controls.Add(r3,0,2);
        var buttons=MakeRow();buttons.Controls.Add(read);buttons.Controls.Add(stop);buttons.Controls.Add(trace);
        foreach(var p in Pages)
        {
            var page=new TabPage(p.Caption);
            var note=new Label{Dock=DockStyle.Top,Height=37,Padding=new Padding(8,6,0,0),AutoEllipsis=true,Text=p.Help};
            var grid=new DataGridView{Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
                RowHeadersVisible=false,AutoGenerateColumns=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None,MultiSelect=false};
            page.Controls.Add(grid);if(p.Id==Report.Trend)page.Controls.Add(chart);page.Controls.Add(note);
            tabs.TabPages.Add(page);grids.Add(p.Id,grid);notes.Add(p.Id,note);
        }
        layout.Controls.Add(filters,0,0);layout.Controls.Add(buttons,0,1);layout.Controls.Add(tabs,0,2);layout.Controls.Add(status,0,3);Controls.Add(layout);
        asset.Items.AddRange(new[]{new Choice(Asset.Gold),new Choice(Asset.RedDiamond),new Choice(Asset.BlueDiamond),new Choice(Asset.Item)});
        asset.SelectedIndex=0;bucket.Items.AddRange(new object[]{"일별","시간별"});bucket.SelectedIndex=0;item.Enabled=false;
        DateTime now=DateTime.UtcNow;to.Value=now.AddMinutes(1);from.Value=now.AddDays(-7).AddMinutes(1);
        foreach(var control in new Control[]{group,asset,bucket,item,account,character,channel,from,to,threshold,linked})
        {
            if(control is ComboBox c)c.SelectedIndexChanged+=(_,_)=>Changed();
            if(control is TextBox t)t.TextChanged+=(_,_)=>Changed();
            if(control is DateTimePicker d)d.ValueChanged+=(_,_)=>Changed();
            if(control is NumericUpDown n)n.ValueChanged+=(_,_)=>Changed();
            if(control is CheckBox b)b.CheckedChanged+=(_,_)=>Changed();
        }
        tabs.SelectedIndexChanged+=(_,_)=>Buttons();
        grids[Report.Review].SelectionChanged+=(_,_)=>Buttons();
        trace.Click+=(_,_)=>OpenTransaction();
        read.Click+=async (_,_)=>await QueryAsync();stop.Click+=(_,_)=>running?.Cancel();reload.Click+=(_,_)=>Reload();
        FormClosing+=(_,e)=>{if(running!=null){closing=true;e.Cancel=true;running.Cancel();}};
        StudioTheme.Apply(this);StudioTheme.StylePrimary(read);
        Reload();
    }
    private static FlowLayoutPanel MakeRow()=>new(){Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true,Margin=new Padding(0),Padding=new Padding(0,3,0,0)};
    private static void Pair(FlowLayoutPanel row,string name,Control item)
    {
        row.Controls.Add(new Label{Text=name,AutoSize=true,Margin=new Padding(6,7,3,0)});
        item.Margin=new Padding(0,3,6,2);row.Controls.Add(item);
    }
    private void Reload()
    {
        if(running!=null)return;updating=true;
        int? selected=(group.SelectedItem as Target)?.GroupId;
        try
        {
            group.Items.Clear();var targets=EventLogBrowserService.LoadTargets(root).Where(x=>x.GroupId>0).ToArray();
            group.Items.AddRange(targets.Cast<object>().ToArray());
            group.SelectedItem=targets.FirstOrDefault(x=>x.GroupId==selected)??targets.FirstOrDefault(x=>x.Enabled)??targets.FirstOrDefault();
            status.Text=EventLogBrowserService.Supported?"읽기 전용 환경 변수: "+(group.SelectedItem as Target)?.EnvironmentName:"MySqlConnector 미포함 빌드 — 조회 비활성화";
        }
        catch(Exception ex){group.Items.Clear();status.Text="그룹 설정 확인 필요: "+ex.GetType().Name;}
        finally{updating=false;Clear();Buttons();}
    }
    private void Buttons()
    {
        read.Enabled=running==null&&group.SelectedItem is Target&&EventLogBrowserService.Supported;
        stop.Enabled=running!=null;reload.Enabled=running==null;
        trace.Enabled=running==null&&currentRequest!=null&&tabs.SelectedIndex==(int)Report.Review&&SelectedTransaction().HasValue;
    }
    private Guid? SelectedTransaction()
    {
        var row=grids[Report.Review].CurrentRow;
        return row!=null&&row.Cells.Count>0&&Guid.TryParse(Convert.ToString(row.Cells[0].Value),out var id)&&id!=Guid.Empty?id:null;
    }
    private void OpenTransaction()
    {
        var id=SelectedTransaction();var r=currentRequest;
        if(r==null||!id.HasValue||running!=null)return;
        using var dialog=new EventLogBrowserDialog(root,r.Target.GroupId,r.FromUtc,r.ToUtc,id);
        dialog.ShowDialog(this);
    }
    private void Clear()
    {
        currentRequest=null;
        foreach(var grid in grids.Values){grid.Rows.Clear();grid.Columns.Clear();}
        foreach(var p in Pages)notes[p.Id].Text=p.Help;
        chart.Set(Array.Empty<string[]>(),null);
    }
    private void Changed()
    {
        if(updating||running!=null)return;
        item.Enabled=(asset.SelectedItem as Choice)?.Asset==Asset.Item;
        Clear();status.Text="필터 변경 — 통계 조회 버튼을 누르세요.";Buttons();
    }
    private static long? Positive(TextBox t)
    {
        if(string.IsNullOrWhiteSpace(t.Text))return null;
        if(!long.TryParse(t.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var v)||v<=0)
            throw new ArgumentException("ID는 양의 정수로 입력하세요.");
        return v;
    }
    private Request CaptureRequest()
    {
        var g=group.SelectedItem as Target??throw new ArgumentException("그룹 LogDB 선택 필요");
        var a=((Choice)asset.SelectedItem!).Asset;
        long? i=a==Asset.Item?Positive(item):null,c=Positive(channel);
        if(i>uint.MaxValue||c>int.MaxValue)throw new ArgumentException("아이템 또는 채널 ID 범위 초과");
        DateTime UtcMinute(DateTime v)=>new(v.Year,v.Month,v.Day,v.Hour,v.Minute,0,DateTimeKind.Utc);
        var r=new Request(g,UtcMinute(from.Value),UtcMinute(to.Value),
            a,i.HasValue?(uint)i.Value:null,bucket.SelectedIndex==0?Bucket.Day:Bucket.Hour,Positive(account),Positive(character),
            c.HasValue?(int)c.Value:null,(long)threshold.Value,linked.Checked);
        EconomyDashboardService.Validate(r);return r;
    }
    private async Task QueryAsync()
    {
        if(running!=null)return;
        Request request;
        try{request=CaptureRequest();}catch(ArgumentException ex){status.Text=ex.Message;return;}
        Clear();var cts=new CancellationTokenSource(TimeSpan.FromSeconds(60));running=cts;filters.Enabled=false;Buttons();
        status.Text="읽기 전용 통계 조회 중...";
        try
        {
            var result=await ReadAsync(request,cts.Token);cts.Token.ThrowIfCancellationRequested();
            if(closing)return;
            foreach(var table in result.Tables)
            {
                var grid=grids[table.Report];
                foreach(var heading in table.Headers)
                    grid.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=heading,Width=heading=="TransactionId"?245:heading.Contains("UTC")?160:125,SortMode=DataGridViewColumnSortMode.NotSortable});
                foreach(var row in table.Rows)grid.Rows.Add(row.Cast<object>().ToArray());
                notes[table.Report].Text=Pages.First(p=>p.Id==table.Report).Help+" · "+table.Rows.Length+"행"+(table.Truncated?" (상한 도달, 일부 표시)":"");
                if(table.Report==Report.Trend)chart.Set(table.Rows,request);
            }
            currentRequest=request;
            if(!result.LinkedAvailable)notes[Report.Linked].Text=request.IncludeLinked?"003 증거 테이블 없음 — 연결 사유 집계 미제공":"연결 사유 집계 선택 해제";
            status.Text=$"{request.Target} · 조회 시작 {result.CapturedUtc:yyyy-MM-dd HH:mm:ss} UTC · {EconomyDashboardService.Label(request.Asset)}"+
                (request.ItemId.HasValue?$" #{request.ItemId}":"")+(result.Numeric?" · 숫자형 로그":" · 기존 로그")+" · LogDB에 수집된 기록 기준";
        }
        catch(OperationCanceledException){Clear();status.Text="조회 취소 또는 제한 시간 초과";}
        catch(Exception ex){Clear();status.Text="조회 실패: "+ex.GetType().Name+" — 전용 계정, 기존 002/003 스키마 및 DB 상태 확인";}
        finally{running=null;cts.Dispose();filters.Enabled=true;Buttons();if(closing)BeginInvoke(new Action(Close));}
    }

    // Paired bars in one selected asset's unit; gaps retain their chronological positions.
    private sealed class MovementChart : Control
    {
        private string[][] rows=Array.Empty<string[]>();private Request? request;
        public MovementChart(){DoubleBuffered=true;ResizeRedraw=true;}
        internal void Set(string[][] value,Request? filter){rows=value;request=filter;Invalidate();}
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);var g=e.Graphics;
            using var text=new SolidBrush(ForeColor);using var gains=new SolidBrush(Color.FromArgb(38,145,112));
            using var consumes=new SolidBrush(Color.FromArgb(202,107,67));using var axis=new Pen(Color.Gray);
            g.DrawString("증가 ■",Font,gains,12,8);g.DrawString("감소 ■",Font,consumes,95,8);
            if(request==null||rows.Length==0){g.DrawString("표시할 통계 없음",Font,text,12,42);return;}
            var list=new List<(DateTime Utc,decimal Gain,decimal Consume)>();
            foreach(var r in rows)
                if(r.Length>=3&&DateTime.TryParseExact(r[0],"yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)&&
                   decimal.TryParse(r[1],NumberStyles.Number,CultureInfo.InvariantCulture,out var plus)&&
                   decimal.TryParse(r[2],NumberStyles.Number,CultureInfo.InvariantCulture,out var minus)&&plus>=0&&minus>=0)
                    list.Add((time,plus,minus));
            if(list.Count==0)return;
            decimal max=list.Max(x=>Math.Max(x.Gain,x.Consume));if(max<=0)max=1;
            DateTime start=request.Bucket==Bucket.Day?request.FromUtc.Date:new DateTime(request.FromUtc.Year,request.FromUtc.Month,request.FromUtc.Day,request.FromUtc.Hour,0,0,DateTimeKind.Utc);
            double interval=request.Bucket==Bucket.Day?86400:3600;
            double count=Math.Max(1,Math.Ceiling((request.ToUtc-start).TotalSeconds/interval));
            float x0=65,y0=33,w=Math.Max(10,Width-85),h=Math.Max(10,Height-65),cell=w/(float)count;
            g.DrawLine(axis,x0,y0+h,x0+w,y0+h);g.DrawLine(axis,x0,y0,x0,y0+h);
            g.DrawString(max.ToString("0.##",CultureInfo.InvariantCulture),Font,text,5,y0);
            foreach(var v in list)
            {
                float x=x0+(float)((v.Utc-start).TotalSeconds/interval)*cell,bw=Math.Max(0.5f,cell*0.35f);
                float gh=(float)(v.Gain/max)*h,ch=(float)(v.Consume/max)*h;
                if(gh>0)g.FillRectangle(gains,x,y0+h-gh,bw,gh);
                if(ch>0)g.FillRectangle(consumes,x+bw,y0+h-ch,bw,ch);
            }
            g.DrawString(start.ToString("MM-dd HH:mm"),Font,text,x0,y0+h+4);
            string end=request.ToUtc.ToString("MM-dd HH:mm")+" UTC";
            g.DrawString(end,Font,text,Math.Max(x0,Width-g.MeasureString(end,Font).Width-10),y0+h+4);
        }
    }
}
