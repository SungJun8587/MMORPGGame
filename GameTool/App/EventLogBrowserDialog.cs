using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Core.EventLog;
using static Game.Tool.EventLogBrowserService;
using QueryCursor = Game.Tool.EventLogBrowserService.Cursor;

namespace Game.Tool;

internal sealed class EventLogBrowserDialog : Form
{
    private sealed record CategoryChoice(EventCategory? Value,string Label) { public override string ToString()=>Label; }
    private sealed record ModeChoice(Mode Value,string Label) { public override string ToString()=>Label; }
    private readonly string root;
    private readonly ComboBox target=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=245};
    private readonly ComboBox mode=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=165};
    private readonly ComboBox category=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=145};
    private readonly ComboBox reason=new(){DropDownStyle=ComboBoxStyle.DropDown,Width=175,MaxLength=80};
    private readonly DateTimePicker from=new(){Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm:ss",Width=165};
    private readonly DateTimePicker to=new(){Format=DateTimePickerFormat.Custom,CustomFormat="yyyy-MM-dd HH:mm:ss",Width=165};
    private readonly TextBox account=new(){Width=100,MaxLength=19},character=new(){Width=100,MaxLength=19},channel=new(){Width=55,MaxLength=10};
    private readonly TextBox transaction=new(){Width=245,MaxLength=36},correlation=new(){Width=245,MaxLength=36};
    private readonly NumericUpDown threshold=new(){Minimum=0,Maximum=long.MaxValue,ThousandsSeparator=true,Width=120};
    private readonly Button search=new(){Text="조회",AutoSize=true},cancel=new(){Text="취소",AutoSize=true,Enabled=false},
        prev=new(){Text="이전",AutoSize=true,Enabled=false},next=new(){Text="다음",AutoSize=true,Enabled=false},
        trace=new(){Text="선택 거래 추적",AutoSize=true,Enabled=false},links=new(){Text="선택 거래의 연결 사유",AutoSize=true,Enabled=false},
        reload=new(){Text="그룹 새로 고침",AutoSize=true};
    private readonly Label status=new(){Dock=DockStyle.Fill,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
    private readonly TextBox details=new(){Multiline=true,ReadOnly=true,WordWrap=false,ScrollBars=ScrollBars.Both,Dock=DockStyle.Fill,Font=new Font("Consolas",10)};
    private readonly DataGridView grid=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,AllowUserToDeleteRows=false,
        AllowUserToOrderColumns=true,AutoGenerateColumns=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.None,
        RowHeadersVisible=false,SelectionMode=DataGridViewSelectionMode.FullRowSelect,MultiSelect=false};
    private readonly TableLayoutPanel filters=new(){Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Margin=new Padding(0)};
    private CancellationTokenSource? running;
    private Filter? activeFilter;
    private QueryCursor? currentCursor,nextCursor;
    private readonly Stack<QueryCursor?> history=new();
    private bool closing,updating,hasTargets;

    internal EventLogBrowserDialog(string repositoryRoot,int? initialGroup=null,DateTime? fromUtc=null,DateTime? toUtc=null,Guid? initialTransaction=null)
    {
        root=repositoryRoot; Text="게임 이벤트 · 경제 거래 조회"; StartPosition=FormStartPosition.CenterParent;
        Size=new Size(1390,850); MinimumSize=new Size(900,630);
        var layout=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,168));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute,30));
        for(int n=0;n<4;n++) filters.RowStyles.Add(new RowStyle(SizeType.Percent,25));
        var row1=MakeRow(); Pair(row1,"LogDB",target); row1.Controls.Add(reload); Pair(row1,"조회 유형",mode); Pair(row1,"분류",category);
        var row2=MakeRow(); Pair(row2,"UTC 시작",from); Pair(row2,"UTC 종료(미포함)",to); Pair(row2,"계정 ID",account); Pair(row2,"캐릭터 ID",character); Pair(row2,"채널",channel);
        var row3=MakeRow(); Pair(row3,"TransactionId",transaction); Pair(row3,"CorrelationId",correlation);
        var row4=MakeRow(); Pair(row4,"사유(enum)",reason); Pair(row4,"증가 검토 기준(0=끔)",threshold);
        filters.Controls.Add(row1,0,0); filters.Controls.Add(row2,0,1); filters.Controls.Add(row3,0,2); filters.Controls.Add(row4,0,3);
        var commands=MakeRow();
        foreach(var b in new[]{search,cancel,prev,next,trace,links}) commands.Controls.Add(b);
        var archives=new Button{Text="현재·과거 통합 검색",AutoSize=true};
        commands.Controls.Add(archives);
        archives.Click+=(_,_)=>{
            if(running!=null)return;
            using var dialog=new ArchiveLogBrowserDialog(root,(target.SelectedItem as Target)?.GroupId,
                DateTime.SpecifyKind(from.Value,DateTimeKind.Utc),DateTime.SpecifyKind(to.Value,DateTimeKind.Utc));
            dialog.ShowDialog(this);
        };
        var split=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal,Size=new Size(900,480),SplitterDistance=260,Panel1MinSize=140,Panel2MinSize=120};
        split.Panel1.Controls.Add(grid); split.Panel2.Controls.Add(details);
        layout.Controls.Add(filters,0,0); layout.Controls.Add(commands,0,1); layout.Controls.Add(split,0,2); layout.Controls.Add(status,0,3);
        Controls.Add(layout);
        foreach(var col in new (string Name,int Width)[]{("UTC",160),("증거",110),("분류",125),("이벤트",155),("결과",105),
            ("계정",95),("캐릭터",95),("채널",65),("TransactionId",250),("CorrelationId",250),("사유",145),
            ("자산",90),("변동",95),("이전",95),("이후",95),("검토 후보",220),("LogId",110),("등록 UTC",190)})
            grid.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=col.Name,Width=col.Width,SortMode=DataGridViewColumnSortMode.NotSortable});
        mode.Items.AddRange(new object[]{new ModeChoice(Mode.Events,"전체 이벤트"),new ModeChoice(Mode.LinkedReasons,"확정 거래 연결 사유")});
        mode.SelectedIndex=0;
        category.Items.Add(new CategoryChoice(null,"전체"));
        foreach(var value in Enum.GetValues<EventCategory>()) category.Items.Add(new CategoryChoice(value,CategoryLabel(value)));
        category.SelectedIndex=0;
        reason.Items.AddRange(Enum.GetNames<GameplayActionReason>().Concat(Enum.GetNames<CurrencyReason>())
            .Concat(Enum.GetNames<ItemReason>()).Concat(Enum.GetNames<EquipmentReason>()).Distinct().OrderBy(x=>x).Cast<object>().ToArray());
        reason.AutoCompleteMode=AutoCompleteMode.SuggestAppend; reason.AutoCompleteSource=AutoCompleteSource.ListItems;
        to.Value=DateTime.UtcNow.AddMinutes(1); from.Value=to.Value.AddDays(-1);
        reload.Click+=(_,_)=>Reload();
        search.Click+=async (_,_)=>await StartSearchAsync();
        cancel.Click+=(_,_)=>running?.Cancel();
        next.Click+=async (_,_)=>{if(activeFilter!=null&&nextCursor!=null)await NavigateAsync(nextCursor,true);};
        prev.Click+=async (_,_)=>{if(activeFilter!=null&&history.Count>0)await NavigateAsync(history.Peek(),false);};
        trace.Click+=async (_,_)=>await TraceAsync(false);
        links.Click+=async (_,_)=>await TraceAsync(true);
        grid.SelectionChanged+=(_,_)=>ShowSelection();
        foreach(var control in new Control[]{target,mode,category,reason,from,to,account,character,channel,transaction,correlation,threshold})
        {
            if(control is ComboBox cb) cb.SelectedIndexChanged+=(_,_)=>Changed();
            if(control is TextBoxBase || control==reason) control.TextChanged+=(_,_)=>Changed();
            if(control is DateTimePicker d) d.ValueChanged+=(_,_)=>Changed();
            if(control is NumericUpDown n) n.ValueChanged+=(_,_)=>Changed();
        }
        FormClosing+=(_,e)=>{if(running!=null){closing=true; e.Cancel=true; running.Cancel();}};
        Shown+=(_,_)=> { split.SplitterDistance=Math.Max(split.Panel1MinSize,split.Height*58/100); };
        StudioTheme.Apply(this); StudioTheme.StylePrimary(search);
        Reload();
        if(initialGroup.HasValue)
        {
            var desired=target.Items.Cast<Target>().FirstOrDefault(x=>x.GroupId==initialGroup.Value);
            if(desired!=null)
            {
                target.SelectedItem=desired;
                if(toUtc.HasValue)to.Value=toUtc.Value;
                if(fromUtc.HasValue)from.Value=fromUtc.Value;
                if(initialTransaction.HasValue)transaction.Text=initialTransaction.Value.ToString("D");
            }
            else
            {
                target.SelectedIndex=-1;hasTargets=false;UpdateButtons();
                status.Text="요청된 그룹 LogDB를 찾을 수 없습니다. 그룹 설정을 확인하세요.";
            }
        }
    }

    private static FlowLayoutPanel MakeRow()=>new(){Dock=DockStyle.Fill,WrapContents=false,AutoScroll=true,Margin=new Padding(0),Padding=new Padding(0,3,0,1)};
    private static void Pair(FlowLayoutPanel row,string title,Control field)
    {
        row.Controls.Add(new Label{Text=title,AutoSize=true,Margin=new Padding(6,8,3,0)});
        field.Margin=new Padding(0,3,6,2); row.Controls.Add(field);
    }
    private static string CategoryLabel(EventCategory c)=>c switch
    {
        EventCategory.Account=>"회원가입",EventCategory.Auth=>"로그인·인증",EventCategory.Session=>"접속·종료",
        EventCategory.Currency=>"기존 재화(v1)",EventCategory.Gold=>"골드",EventCategory.RedDiamond=>"레드다이아",
        EventCategory.BlueDiamond=>"블루다이아",EventCategory.Equipment=>"장비 획득·소비",
        EventCategory.EquipmentEnhance=>"장비 강화",EventCategory.EquipmentUpgrade=>"장비 등급",
        EventCategory.EquipmentOption=>"장비 옵션",EventCategory.EquipmentSocket=>"장비 소켓",
        EventCategory.EquipmentState=>"장비 상태",EventCategory.Item=>"일반 아이템",EventCategory.GameplayAction=>"콘텐츠 관측",
        EventCategory.EquipOwnership=>"장비 소유 ID",EventCategory.SaveEvidence=>"저장 증거",_=>c.ToString()
    };
    private void Reload()
    {
        if(running!=null)return;
        updating=true;
        int? selected=(target.SelectedItem as Target)?.GroupId;
        try
        {
            target.Items.Clear();
            var targets = LoadTargets(root);
            target.Items.AddRange(targets.Cast<object>().ToArray());
            hasTargets=targets.Length>0;
            if(hasTargets)
            {
                var preferred=targets.FirstOrDefault(x=>x.GroupId==selected)
                    ??targets.FirstOrDefault(x=>x.GroupId>0&&x.Enabled)??targets[0];
                target.SelectedItem=preferred;
            }
            status.Text=Supported?"읽기 전용 환경 변수: "+(target.SelectedItem as Target)?.EnvironmentName:"MySqlConnector 미포함 빌드 — 조회 비활성화";
        }
        catch(Exception ex)
        {hasTargets=false; status.Text="토폴로지 읽기 실패: "+ex.GetType().Name;}
        finally {updating=false; ResetPage(); UpdateButtons();}
    }
    private void Changed()
    {
        if(updating||running!=null)return;
        ResetPage();
        status.Text="필터 변경 — 조회 버튼을 누르세요. "+(target.SelectedItem as Target)?.EnvironmentName;
        UpdateButtons();
    }
    private void ResetPage()
    {activeFilter=null;currentCursor=nextCursor=null;history.Clear();grid.Rows.Clear();details.Clear();}
    private static long? Positive(TextBox b)
    {
        if(string.IsNullOrWhiteSpace(b.Text))return null;
        if(!long.TryParse(b.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var n)||n<=0)
            throw new ArgumentException("ID는 양의 정수로 입력하세요.");
        return n;
    }
    private static Guid? Id(TextBox b)
    {
        if(string.IsNullOrWhiteSpace(b.Text))return null;
        if(!Guid.TryParse(b.Text.Trim(),out var g)||g==Guid.Empty)throw new ArgumentException("ID는 올바른 GUID 형식이어야 합니다.");
        return g;
    }
    private Filter CaptureFilter()
    {
        var selected=target.SelectedItem as Target??throw new ArgumentException("LogDB를 선택하세요.");
        var m=((ModeChoice)mode.SelectedItem!).Value;
        var ch=Positive(channel);
        if(ch>int.MaxValue)throw new ArgumentException("채널 값이 너무 큽니다.");
        var f=new Filter(selected,m,DateTime.SpecifyKind(from.Value,DateTimeKind.Utc),DateTime.SpecifyKind(to.Value,DateTimeKind.Utc),
            Positive(account),Positive(character),ch.HasValue?(int)ch.Value:null,((CategoryChoice)category.SelectedItem!).Value,
            reason.Text.Trim(),Id(transaction),Id(correlation),100,(long)threshold.Value);
        EventLogBrowserService.Validate(f); return f;
    }
    private async Task StartSearchAsync()
    {
        if(running!=null)return;
        try {var f=CaptureFilter(); ResetPage(); if(await ExecuteAsync(f,null)){activeFilter=f;UpdateButtons();}}
        catch(ArgumentException ex){status.Text=ex.Message;}
    }
    private async Task NavigateAsync(QueryCursor? cursor,bool forward)
    {
        if(running!=null||activeFilter==null)return;
        var prior=currentCursor;
        if(await ExecuteAsync(activeFilter,cursor))
        {
            if(forward)history.Push(prior);else history.Pop();
            UpdateButtons();
        }
    }
    private async Task<bool> ExecuteAsync(Filter f,QueryCursor? cursor)
    {
        var cts=new CancellationTokenSource(TimeSpan.FromSeconds(25)); running=cts; filters.Enabled=false;
        status.Text="조회 중..."; UpdateButtons();
        try
        {
            var page=await ReadAsync(f,cursor,cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if(closing)return false;
            grid.Rows.Clear();details.Clear();
            foreach(var r in page.Rows)
            {
                string evidence=f.Mode==Mode.LinkedReasons?"일치 증거":r.Version switch{1=>"기존",2=>"확정 경제",3=>"관측",4=>"확정 소유",5=>r.Kind=="SaveReasonCommitted"?"확정 저장":"저장 후보",_=>"기타"};
                string label=Enum.TryParse<EventCategory>(r.Category,out var cat)?CategoryLabel(cat):r.Category;
                int idx=grid.Rows.Add(r.Key.Utc.ToString("yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture),evidence,label,r.Kind,r.Result,
                    r.Account,r.Character,r.Channel,r.Transaction,r.Correlation,r.Reason,r.Asset,r.Delta,r.Before,r.After,r.Review,r.LogId,r.CreatedUtc);
                grid.Rows[idx].Tag=r;
            }
            currentCursor=cursor;nextCursor=page.Next;
            status.Text=$"{f.Target} · {page.Rows.Length}건"+(page.Next!=null?" · 다음 페이지 있음":" · 마지막 페이지")+
                " · UTC · 검토 후보는 이상거래 확정이 아닙니다.";
            ShowSelection();return true;
        }
        catch(OperationCanceledException){status.Text="조회 취소 또는 제한 시간 초과";return false;}
        catch(Exception ex){status.Text="조회 실패: "+ex.GetType().Name+" — 연결 환경 변수, LogDB 권한 및 003 스키마 확인";return false;}
        finally
        {
            running=null;cts.Dispose();filters.Enabled=true;UpdateButtons();
            if(closing)BeginInvoke(new Action(Close));
        }
    }
    private Row? Selected=>grid.CurrentRow?.Tag as Row;
    private void ShowSelection()
    {
        var r=Selected;
        details.Text=r==null?"":FormatPayload(r.Payload);
        UpdateButtons();
    }
    private void UpdateButtons()
    {
        bool idle=running==null;
        search.Enabled=idle&&hasTargets&&Supported;reload.Enabled=idle;cancel.Enabled=!idle;
        prev.Enabled=idle&&activeFilter!=null&&history.Count>0;next.Enabled=idle&&activeFilter!=null&&nextCursor!=null;
        bool hasTx=idle&&Selected is Row row&&Guid.TryParse(row.Transaction,out var id)&&id!=Guid.Empty;
        trace.Enabled=hasTx;links.Enabled=hasTx&&(target.SelectedItem as Target)?.GroupId>0;
    }
    private async Task TraceAsync(bool linked)
    {
        var r=Selected;if(r==null||!Guid.TryParse(r.Transaction,out _))return;
        updating=true;
        try
        {
            mode.SelectedIndex=linked?1:0; category.SelectedIndex=0;reason.Text="";correlation.Clear();
            transaction.Text=r.Transaction; account.Clear(); character.Clear();channel.Clear();
        }
        finally{updating=false;}
        await StartSearchAsync();
    }
}
